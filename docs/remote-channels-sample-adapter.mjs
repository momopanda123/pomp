#!/usr/bin/env node
// POMP external adapter sample: protocol v1 over stdio (docs/remote-channels.md §8).
//
// The "messenger" is a tiny chat page this script serves on http://127.0.0.1:8787 (SAMPLE_PORT changes the port).
// POMP starts the script, talks to it with one JSON message per line on stdin/stdout, and the page talks to the script
// over plain HTTP. Replace the page with your messenger's API (bot polling, webhook, SDK) to build a real adapter.
//
// Remote tab: type "External program (stdio)", command "node", argument = the full path of this file.
// The page only answers with the access token in its URL (?t=…): a new random one per start, printed to POMP's log as
// "Sample chat: http://127.0.0.1:8787/?t=…" (or set SAMPLE_TOKEN in the connector's environment variables to fix it).
// Requests must also come to 127.0.0.1/localhost (no DNS rebinding), from the page itself (no cross-site posts), as JSON.
// Rules: stdout carries ONLY protocol messages; write diagnostics to stderr (POMP logs them). No dependencies.
import { createServer } from "node:http";
import { createInterface } from "node:readline";
import { randomBytes, timingSafeEqual } from "node:crypto";

const port = Number(process.env.SAMPLE_PORT || 8787);
const token = process.env.SAMPLE_TOKEN || randomBytes(16).toString("hex");
const hosts = ["127.0.0.1:" + port, "localhost:" + port];
const messages = []; // what the page shows: { id, from, text, buttons }
let version = 0;     // bumps on every change so the page knows when to redraw
let nextId = 1;

// ---- POMP side -------------------------------------------------------------------------------------------------
const send = (message) => process.stdout.write(JSON.stringify(message) + "\n");
const log = (text) => process.stderr.write(text + "\n");
const show = (from, text, buttons = []) => {
  const id = "s" + nextId++;
  messages.push({ id, from, text, buttons });
  version++;
  return id;
};

createInterface({ input: process.stdin }).on("line", (line) => {
  let message;
  try { message = JSON.parse(line); } catch { return log("not JSON: " + line.slice(0, 80)); }
  switch (message.type) {
    case "init": // POMP is ready: say hello first (within 15 s), declaring what this messenger can do.
      if (!message.test) startPage(); // test: the Remote tab's connection test only wants the hello
      send({
        type: "hello", protocol: 1, name: "Sample web chat",
        capabilities: { buttons: true, edit: true, threads: false, attachments: false, approvals: false, maxMessageLength: 4000, markup: "markdown" },
      });
      send({ type: "identity", identity: "POMP (http://127.0.0.1:" + port + ")" });
      break;
    case "message.send": { // POMP answers: show it and return its id so POMP can edit it later
      const id = show("POMP", message.text, message.buttons || []);
      send({ type: "result", re: message.re, ok: true, messageId: id });
      break;
    }
    case "message.edit": { // progress updates replace an earlier message
      const target = messages.find((m) => m.id === message.messageId);
      if (target) { target.text = message.text; target.buttons = message.buttons || []; version++; }
      send({ type: "result", re: message.re, ok: Boolean(target), error: target ? undefined : "unknown message" });
      break;
    }
    case "shutdown":
      process.exit(0);
  }
});
process.stdin.on("end", () => process.exit(0)); // POMP went away

// ---- "Messenger" side: a one-room chat page --------------------------------------------------------------------
const page = `<!doctype html><meta charset="utf-8"><title>POMP sample chat</title>
<style>body{font:14px system-ui;max-width:720px;margin:2em auto}pre{white-space:pre-wrap;background:#f4f4f4;padding:.5em}</style>
<div id="log"></div><form id="f"><input id="t" style="width:80%" placeholder="Message or /help" autofocus><button>Send</button></form>
<script>
let seen = -1;
const q = "?t=" + encodeURIComponent(new URLSearchParams(location.search).get("t") || "");
const post = (path, body) => fetch(path + q, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
f.onsubmit = (e) => { e.preventDefault(); if (t.value) post("/say", { text: t.value }); t.value = ""; };
async function poll() {
  const { version, messages } = await (await fetch("/messages" + q)).json();
  if (version !== seen) {
    seen = version;
    log.innerHTML = "";
    for (const m of messages) {
      const div = document.createElement("div");
      div.innerHTML = "<b></b><pre></pre>";
      div.querySelector("b").textContent = m.from;
      div.querySelector("pre").textContent = m.text;
      for (const b of m.buttons) {
        const button = document.createElement("button");
        button.textContent = b.label;
        button.onclick = () => post("/press", { action: b.id, messageId: m.id });
        div.appendChild(button);
      }
      log.appendChild(div);
    }
  }
  setTimeout(poll, 1000);
}
poll();
</script>`;

// Only the page itself may talk to the server: right token, right host, same origin, JSON bodies.
function allowed(req, url) {
  const given = Buffer.from(url.searchParams.get("t") || "");
  const tokenOk = given.length === token.length && timingSafeEqual(given, Buffer.from(token));
  const origin = req.headers.origin;
  const originOk = !origin || hosts.some((host) => origin === "http://" + host);
  return tokenOk && hosts.includes(req.headers.host) && originOk;
}

function startPage() {
  if (startPage.started) return;
  startPage.started = true;
  createServer((req, res) => {
    const url = new URL(req.url, "http://127.0.0.1");
    const reply = (status, body = "") => { res.statusCode = status; res.end(body); };
    if (!allowed(req, url)) return reply(403);
    if (req.method === "GET" && url.pathname === "/") return res.setHeader("Content-Type", "text/html; charset=utf-8"), reply(200, page);
    if (req.method === "GET" && url.pathname === "/messages") return reply(200, JSON.stringify({ version, messages }));
    if (req.method !== "POST" || !(req.headers["content-type"] || "").startsWith("application/json")) return reply(415);
    let body = "";
    req.on("data", (chunk) => { body += chunk; if (body.length > 65536) req.destroy(); });
    req.on("end", () => {
      let input;
      try { input = JSON.parse(body); } catch { return reply(400); }
      const user = { room: "web", roomName: "Browser", user: "me", userName: "Me", direct: true, at: Date.now() };
      if (url.pathname === "/say" && typeof input.text === "string" && input.text) {
        const id = show("Me", input.text);
        send({ type: "message.in", id, ...user, text: input.text }); // a direct message, so POMP treats it as addressed
      } else if (url.pathname === "/press" && typeof input.action === "string") {
        send({ type: "action.in", ...user, action: input.action, messageId: String(input.messageId || "") });
      } else {
        return reply(400);
      }
      reply(204);
    });
  }).listen(port, "127.0.0.1", () => {
    const link = "Sample chat: http://127.0.0.1:" + port + "/?t=" + token;
    log(link);                                  // POMP's debug log
    send({ type: "log", level: "info", message: link }); // POMP's log at info level
  });
}
