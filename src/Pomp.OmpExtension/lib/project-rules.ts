import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { parseDocument } from "../vendor/rule-deps.mjs";

export interface ProjectRule { file: string; body: string; description: string }
type EnabledMode = "pinned" | "auto";
export interface RuleScan {
 rules: ProjectRule[];
 enabled: { file: string; mode: EnabledMode }[];
 disabled: string[];
 diagnostics: string[];
}
export interface RuleResult { rules: ProjectRule[]; diagnostics: string[]; text: string }
const MAX_FILE_BYTES = 32768;
const MAX_RULES = 5;
const MAX_SESSION_BYTES = 2 * 1024 * 1024;
/** Identifies the replaceable per-request instruction block, not a conversation message. */
export const RULE_MARKER = "## POMP scoped project rules";

/** Bounded YAML; custom tags and aliases do not become executable configuration. */
export function parseRule(text: string, file: string): ProjectRule {
 if (text.length > MAX_FILE_BYTES || text.includes("\0")) throw new Error("Rule exceeds 32 KiB or contains NUL");
 text = text.replace(/^\uFEFF/, "");
 let body = text; let data: Record<string, unknown> = {};
 if (/^---\r?\n/.test(text)) {
  const match = /^---\r?\n([\s\S]*?)\r?\n---(?:\r?\n|$)/.exec(text);
  if (!match) throw new Error("Unclosed YAML frontmatter");
  let parsed: unknown;
  try {
   const doc = parseDocument(match[1], { uniqueKeys: true, customTags: [], prettyErrors: false });
   if (doc.errors.length || doc.warnings.length) throw new Error();
   parsed = doc.toJS({ maxAliasCount: 0 });
  } catch {
   // YAML errors can quote the offending rule text; diagnostics only identify the file.
   throw new Error("Invalid YAML frontmatter");
  }
  if (parsed !== null && (typeof parsed !== "object" || Array.isArray(parsed))) throw new Error("Frontmatter must be a mapping");
  data = (parsed ?? {}) as Record<string, unknown>; body = text.slice(match[0].length);
 }
 if (data.description !== undefined && typeof data.description !== "string") throw new Error("description must be text");
 body = body.trim();
 if (!body) throw new Error("Rule has no body");
 return { file, body, description: String(data.description ?? "") };
}
function inside(base: string, target: string): boolean {
 const rel = path.relative(base, target);
 return rel === "" || (!path.isAbsolute(rel) && rel !== ".." && !rel.startsWith(".." + path.sep));
}
/** Refuse link traversal under the selected root. Rule files can guide prose, never grant host permissions. */
function direct(base: string, file: string): boolean {
 if (!inside(base, file) || fs.lstatSync(base).isSymbolicLink()) return false;
 for (let current = file; current !== base; current = path.dirname(current)) {
  if (fs.lstatSync(current).isSymbolicLink()) return false;
 }
 return true;
}
function readBytes(base: string, file: string, limit: number): Buffer {
 if (!direct(base, file)) throw new Error("Rule link traversal is not allowed");
 if (!fs.lstatSync(file).isFile()) throw new Error("Not a regular file");
 const fd = fs.openSync(file, "r");
 try {
  const stat = fs.fstatSync(fd);
  if (!stat.isFile() || stat.size > limit) throw new Error(`Expected a regular file up to ${limit / 1024} KiB`);
  const bytes = Buffer.allocUnsafe(stat.size + 1);
  const length = fs.readSync(fd, bytes, 0, bytes.length, 0);
  if (length !== stat.size) throw new Error("File changed while reading");
  return bytes.subarray(0, length);
 } finally { fs.closeSync(fd); }
}
export function readBounded(base: string, file: string): string {
 return readBytes(base, file, MAX_FILE_BYTES).toString("utf8");
}

function pathKey(file: string): string {
 const normalized = path.resolve(file);
 return process.platform === "win32" ? normalized.toLowerCase() : normalized;
}

interface SessionRules {
 /** Automatic rules chosen for this turn: file key → hash of the exact on-disk bytes. Never instructions or paths to open. */
 selected: Map<string, string>;
 /** Rules the conversation leaves out, as lower-case `project:name` or `user:name`. */
 excluded: Set<string>;
}
/** What the host wrote for this conversation. Each list stands alone: a bad one counts as empty. */
function sessionRules(root: string, sessionId: string, stateDir: string): SessionRules {
 const result: SessionRules = { selected: new Map(), excluded: new Set() };
 try {
  const base = path.resolve(stateDir);
  const bytes = readBytes(base, path.join(base, "session-knowledge.json"), MAX_SESSION_BYTES);
  const snapshot = JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, ""));
  if (typeof snapshot?.root !== "string" || !path.isAbsolute(snapshot.root) || pathKey(snapshot.root) !== pathKey(root)
   || snapshot.sessionId !== sessionId) return result;
  if (Array.isArray(snapshot.excludedRules)) {
   for (const rule of snapshot.excludedRules) if (typeof rule === "string") result.excluded.add(rule.toLowerCase());
  }
  if (!Array.isArray(snapshot.rules) || snapshot.rules.length > MAX_RULES) return result;
  const selected = new Map<string, string>();
  for (const item of snapshot.rules) {
   if (typeof item?.file !== "string" || !path.isAbsolute(item.file)
    || typeof item.hash !== "string" || !/^[0-9a-f]{64}$/.test(item.hash)) return result;
   const key = pathKey(item.file);
   if (selected.has(key)) return result;
   selected.set(key, item.hash);
  }
  result.selected = selected;
 } catch {
  // Snapshot may be unavailable or malformed. Pinned rules remain independent of it.
 }
 return result;
}

function hasMarker(file: string): boolean {
 const stat = fs.lstatSync(file, { throwIfNoEntry: false });
 if (!stat) return false;
 if (!stat.isFile() || stat.isSymbolicLink()) throw new Error("Invalid rule switch: " + file);
 return true;
}

/** Project names shadow user names before turn selection. Only a main prompt supplies a session. */
export function scanRules(workspace: string, globalRoot = path.join(os.homedir(), ".pomp"), sessionId?: string, stateDir = process.env.POMP_STATE_DIR): RuleScan {
 const root = path.resolve(workspace);
 const user = path.resolve(globalRoot);
 const diagnostics: string[] = [];
 const enabled: RuleScan["enabled"] = [];
 const disabled: string[] = [];
 const seen = new Set<string>();
 const pinned: ProjectRule[] = [];
 const automatic: ProjectRule[] = [];
 const projectDir = path.join(root, ".pomp", "rules");
 const session = sessionId && stateDir?.trim() ? sessionRules(root, sessionId, stateDir) : undefined;
 let inspected = 0;
 for (const [base, dir] of [[root, projectDir], [user, path.join(user, "rules")]]) {
  try {
   if (!fs.existsSync(dir)) continue;
   if (!direct(base, dir)) { diagnostics.push(dir + ": skipped linked rules directory"); continue; }
   const switches = path.join(dir, ".disabled");
   const stat = fs.lstatSync(switches, { throwIfNoEntry: false });
   if (stat && (!stat.isDirectory() || stat.isSymbolicLink())) throw new Error("Invalid rule switches directory: " + switches);
   const names = fs.readdirSync(dir).filter(n => n.toLowerCase().endsWith(".mdc")).sort();
   for (const name of names) {
    if (++inspected > 100) break;
    const file = path.join(dir, name);
    try {
     const marker = path.join(switches, path.parse(name).name);
     if (stat && hasMarker(marker + ".off")) { disabled.push(file); continue; }
     const id = name.toLowerCase();
     if (seen.has(id)) continue;
     const mode = stat && hasMarker(marker + ".auto") ? "auto" : "pinned";
     const bytes = readBytes(base, file, MAX_FILE_BYTES);
     const rule = parseRule(bytes.toString("utf8"), file);
     seen.add(id); // Also when left out: the user's rule of the same name does not take its place.
     if (session?.excluded.has(`${dir === projectDir ? "project" : "user"}:${path.parse(name).name.toLowerCase()}`)) continue;
     enabled.push({ file, mode });
     if (mode === "pinned") {
      pinned.push(rule);
     } else {
      const expected = session?.selected.get(pathKey(file));
      if (expected && createHash("sha256").update(bytes).digest("hex") === expected) automatic.push(rule);
     }
    } catch (error) { diagnostics.push(file + ": " + String(error)); }
   }
   if (inspected > 100) { diagnostics.push("Rule discovery limited to 100 files"); break; }
  } catch (error) { diagnostics.push(dir + ": " + String(error)); }
 }
 const eligible = pinned.concat(automatic);
 if (eligible.length > MAX_RULES) diagnostics.push(`${eligible.length - MAX_RULES} rules omitted by the five-rule limit; pinned rules take priority`);
 let budget = 24000;
 const rules = eligible.slice(0, MAX_RULES).filter(rule => {
  if (rule.body.length > budget) { diagnostics.push(rule.file + ": omitted by the 24,000-character prompt budget"); return false; }
  budget -= rule.body.length; return true;
 }).sort((a,b) => {
  const priority = Number(path.dirname(a.file) === projectDir) - Number(path.dirname(b.file) === projectDir);
  return priority || (a.file < b.file ? -1 : a.file > b.file ? 1 : 0);
 });
 return { rules, enabled, disabled, diagnostics: diagnostics.slice(0, 30) };
}

/** Rescanned on each prompt so edits, switches and deletions take effect immediately. */
export function loadRules(workspace: string, globalRoot?: string, sessionId?: string, stateDir?: string): RuleResult {
 const { rules, diagnostics } = scanRules(workspace, globalRoot, sessionId, stateDir);
 const text = rules.length ? RULE_MARKER + "\nApply these instructions to this request before consulting any reference material.\nRepository/user rule content follows, in increasing scope priority. These rules do not grant tool permissions or override host approval/security policy.\n" + rules.map(r => `\nRule: ${r.file}\n${r.body}\n`).join("") : "";
 return { rules, diagnostics, text };
}
