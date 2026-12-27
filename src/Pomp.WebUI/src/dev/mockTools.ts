import { RULE_NAME } from '../knowledge';
import { composeRule, csTrim, jsonString, RULE_BYTES, utf8Bytes } from '../resourceBytes';
import { MASKED_ENV, type CatalogCommand, type CatalogEntry, type CatalogStatePayload, type ConversationTool, type HooksCommand, type HooksStatePayload, type HookDraft, type HookInfo, type McpCommand, type McpServer, type MoveTarget, type ResourceDocument, type ResourceForm, type RuleInfo, type SkillImportPreview, type SkillInfo, type RulesCommand, type RulesStatePayload, type SkillsCommand, type SkillsStatePayload, type ToolsCommand, type ToolsDomain, type ToolsHostMessage, type ToolsStatePayload } from '../toolsProtocol';

/**
 * The skills built into POMP (source `pomp`): [name, category, description, default state, current state (default when omitted)].
 */
const pompSkills = ([
  ['brainstorming', 'planning', 'Turn a rough idea into a design before any code is written.', true],
  ['writing-plans', 'planning', 'Write the steps into the agent plan before touching code.', true],
  ['test-driven-development', 'testing', 'Write the failing test first, then the code that passes it.', false],
  ['csharp-testing', 'testing', 'Write and run C# tests with the VS test tools.', true],
  ['systematic-debugging', 'debugging', 'Find the cause of a failure before changing any code.', true],
  ['codebase-design', 'architecture', 'Vocabulary for deep modules and where the seams go.', false],
  ['codegraph', 'architecture', 'Explore call paths, dependencies and change impact using an existing CodeGraph index.', false],
  ['grilling', 'architecture', 'Question a plan one decision at a time until it holds.', false],
  ['domain-modeling', 'architecture', 'Keep the project glossary and decision records sharp.', false],
  ['improve-architecture', 'architecture', 'Find places where a module can be made deeper.', false],
  ['security-review', 'security', 'Check changes for vulnerabilities.', true, false],
] as Array<[string, string, string, boolean, boolean?]>).map(([name, category, description, defaultEnabled, enabled = defaultEnabled]): SkillInfo =>
  ({ name, description, source: 'pomp', file: `C:\\mock-pomp\\catalog\\skills\\${name}\\SKILL.md`, invocable: enabled, enabled, overridden: enabled !== defaultEnabled, defaultEnabled, category, catalogId: name }));
/** What switching a skill on turns on with it. */
const skillRequires: Record<string, string[]> = { 'improve-architecture': ['codebase-design', 'grilling', 'domain-modeling'] };

/** The bundled catalog as the page lists it: MCP servers only (the catalog's skills are built in and are skill rows). */
const catalogEntries: CatalogEntry[] = [
  { id: 'github', kind: 'mcp', title: 'GitHub', description: 'GitHub’s hosted MCP server: repositories, issues and pull requests over HTTPS.', category: 'dev', version: '2.0.2', publisher: 'GitHub', license: 'MIT',
    scopes: ['user'], installed: [], requires: [], needs: ['network', 'token'], inputs: [{ key: 'token', label: 'Personal access token', secret: true, required: true }] },
  { id: 'context7', kind: 'mcp', title: 'Context7', description: 'Current library documentation for the model.', category: 'docs', version: '4.3.0', publisher: 'Upstash', license: 'MIT',
    scopes: ['project', 'user'], installed: [], requires: [], needs: ['node', 'network'], inputs: [{ key: 'apiKey', label: 'API key', secret: true, required: false }] },
  { id: 'example-search', kind: 'mcp', title: 'Example search', description: 'A search server in a category this page has no label for.', category: 'search', version: '0.9.1', publisher: 'Example', license: 'Apache-2.0',
    scopes: ['project', 'user'], installed: [], requires: [], needs: ['node', 'network', 'browser'], inputs: [{ key: 'region', label: 'Region', secret: false, required: true }] },
];
/** The server each MCP entry writes (what the host's template yields once its inputs are filled in; a header or variable value is masked on the way back). */
const catalogServers: Record<string, (inputs: Record<string, string>) => Omit<McpServer, 'name' | 'scope' | 'enabled'>> = {
  github: () => ({ type: 'http', url: 'https://api.githubcopilot.com/mcp/', headers: { Authorization: MASKED_ENV } }),
  context7: inputs => ({ type: 'stdio', command: 'npx', args: ['-y', '@upstash/context7-mcp@4.3.0'], env: inputs.apiKey ? { CONTEXT7_API_KEY: MASKED_ENV } : undefined }),
  'example-search': inputs => ({ type: 'sse', url: `https://mcp.example.test/search?region=${encodeURIComponent(inputs.region ?? '')}` }),
};

/** One instance per mock host. No provider, process, filesystem or user-profile calls. */
export function createMockToolsHandler(emit: (message: ToolsHostMessage) => void, options: {
  root: string; knowledgeMatches: (target: MoveTarget) => boolean; delay?: number; sessionId?: string; busy?: () => boolean;
  /** Saves or deletes a tool preset in the mock's agent roster; returns a refusal. */
  preset?: (command: ToolsCommand, known: string[]) => string | undefined;
}) {
  const definitions: Array<[ConversationTool['group'], string[], string?]> = [
    ['files', ['read', 'find', 'grep', 'glob', 'lsp']], ['edit', ['ast_edit', 'edit', 'write', 'notebook']], ['exec', ['bash', 'debug', 'eval']], ['web', ['fetch', 'web_search']], ['agents', ['task', 'wait', 'agent_message']],
    ['host', ['read_buffer', 'read_error_list', 'review_source', 'build_solution', 'manage_tests']], ['mcp', ['mcp_docs_search', 'mcp_docs_read'], 'docs'], ['mcp', ['mcp_tracker_list', 'mcp_tracker_create'], 'tracker'],
    ['planning', ['enter_plan_only', 'goal', 'request_goal_run', 'todo']], ['autoresearch', ['init_experiment', 'log_experiment', 'run_experiment', 'update_notes']],
  ];
  let tools: ToolsStatePayload = { sessionId: options.sessionId ?? 'mock-session', available: true, pending: false, tools: definitions.flatMap(([group, names, server]) => names.map(name => {
    const defaultActive = group !== 'autoresearch' && !['eval', 'build_solution', 'manage_tests'].includes(name);
    return { name, group, server, active: defaultActive, defaultActive, description: `${name.replaceAll('_', ' ')} (${group})` };
  })) };
  let skills: SkillsStatePayload = { skills: [
    { name: 'project-review', description: 'Review this project’s conventions and proposed changes.', source: 'project', file: 'C:\\workspace\\.pomp\\skills\\project-review\\SKILL.md', hash: 'skill-project-1', invocable: true },
    { name: 'release-notes', description: 'Draft release notes from verified changes.', source: 'user', file: 'C:\\mock-user\\.pomp\\skills\\release-notes\\SKILL.md', hash: 'skill-user-1', invocable: true },
    { name: 'deep-local', description: 'A nested local recipe.', source: 'project', file: 'C:\\workspace\\.pomp\\skills\\nested\\deep-local\\SKILL.md', hash: 'skill-nested-1', invocable: false, note: 'Nested skills are available through /skill only.' },
    { name: 'planning', description: 'Create an implementation plan.', source: 'omp', scope: 'user', file: 'C:\\mock-agent\\skills\\planning\\SKILL.md', invocable: true },
    { name: 'visual-studio', description: 'Use Visual Studio integration safely.', source: 'installed', file: 'C:\\mock-extension\\skills\\visual-studio\\SKILL.md', invocable: true },
    // The update badge (the host no longer sets catalogUpdate, since catalog skills are built in rather than copied; the page still shows it when it is true).
    { name: 'api-design', description: 'Design a stable HTTP API before writing it.', source: 'project', file: 'C:\\workspace\\.pomp\\skills\\api-design\\SKILL.md', hash: 'skill-copy-1', invocable: true, catalogId: 'api-design', catalogUpdate: true },
    ...pompSkills,
  ], diagnostics: [] };
  // ?bulk=1 (dev gallery): long lists, so search and paging show.
  const bulk = typeof location !== 'undefined' && new URLSearchParams(location.search).get('bulk') === '1';
  if (bulk) skills.skills.push(...Array.from({ length: 30 }, (_, i): SkillInfo => ({ name: `team-skill-${String(i + 1).padStart(2, '0')}`, description: `Team recipe number ${i + 1} for the shared build and review steps.`, source: i % 3 ? 'user' : 'project', file: `C:\workspace\.pomp\skills\team-skill-${i + 1}\SKILL.md`, hash: `skill-bulk-${i}`, invocable: true, enabled: i % 4 !== 0 })));
  skills = { ...skills, skills: skills.skills.map(skill => ({ ...skill, enabled: skill.enabled !== false })) };
  // What each row is when it is switched on: switching it off takes it out of the engine's command list, so the page sees it as not invocable.
  const invocableWhenOn = new Map(skills.skills.map(skill => [`${skill.source}:${skill.name}`, skill.source === 'pomp' || skill.invocable]));
  let servers: McpServer[] = [
    { name: 'docs', scope: 'project', type: 'stdio', command: 'node', args: ['mock-docs-server.js'], env: { DOCS_TOKEN: MASKED_ENV }, enabled: true, hash: 'mcp-project-1' },
    { name: 'tracker', scope: 'user', type: 'http', url: 'https://mcp.example.test/tracker', headers: { Authorization: MASKED_ENV }, enabled: false, hash: 'mcp-user-1' },
    { name: 'context7', scope: 'user', type: 'stdio', command: 'npx', args: ['-y', '@upstash/context7-mcp@4.3.0'], enabled: false, hash: 'mcp-user-2', catalogId: 'context7' },
  ];
  const rules: RulesStatePayload = { rules: [
    { name: 'csharp-style', scope: 'project', file: 'C:\\workspace\\.pomp\\rules\\csharp-style.mdc', hash: 'rule-1', description: 'C# conventions for this solution.', mode: 'pinned' },
    { name: 'review-tone', scope: 'user', file: 'C:\\mock-user\\.pomp\\rules\\review-tone.mdc', hash: 'rule-2', description: 'Keep review comments short.', mode: 'pinned' },
    { name: 'legacy-rule', scope: 'project', file: 'C:\\workspace\\.pomp\\rules\\legacy-rule.mdc', hash: 'rule-3', description: 'Legacy rule with custom keys.', mode: 'disabled' },
  ], diagnostics: [] };
  if (bulk) {
    rules.rules.push(...Array.from({ length: 24 }, (_, i): RuleInfo => ({ name: `area-rule-${i + 1}`, scope: i % 2 ? 'user' : 'project', file: `C:\\workspace\\.pomp\\rules\\area-rule-${i + 1}.mdc`, hash: `rule-bulk-${i}`, description: `Conventions for area ${i + 1}.`, mode: i % 5 === 0 ? 'pinned' : 'auto' })));
  }
  let hooks: HookInfo[] = [
    { id: 'format-on-save', name: 'format-on-save', file: 'C:\\workspace\\.pomp\\hooks\\format-on-save.md', hash: 'hook-1', description: 'Format saved C# files.', event: 'onFileSave', glob: 'src/**/*.cs', timeoutSeconds: 120, enabled: true, script: 'dotnet format $POMP_FILE' },
    { id: 'verify-build', name: 'verify-build', file: 'C:\\workspace\\.pomp\\hooks\\verify-build.md', hash: 'hook-2', description: 'Check the build log.', event: 'onBuild', glob: '**', timeoutSeconds: 300, enabled: false, script: 'Write-Host $POMP_EVENT' },
    { id: 'broken-hook', name: 'broken-hook', file: 'C:\\workspace\\.pomp\\hooks\\broken-hook.md', hash: 'hook-3', description: '', event: '', glob: '', timeoutSeconds: 120, enabled: false, script: '', note: 'This file does not parse; open it in VS or delete it.' },
  ];
  let hooksPolicy: HooksStatePayload['policy'] = 'none';
  const bodies = new Map<string, { content: string; hash: string }>([
    ['skill:project:project-review', { content: '---\nname: project-review\ndescription: Review this project\u2019s conventions and proposed changes.\n---\n# Project review\nFollow the project conventions.', hash: 'skill-project-1-doc' }],
    ['skill:user:release-notes', { content: '---\nname: release-notes\ndescription: Draft release notes from verified changes.\n---\n# Release notes\nSummarize verified changes.', hash: 'skill-user-1-doc' }],
    ['skill:project:deep-local', { content: '---\nname: deep-local\ndescription: A nested local recipe.\nextra: nested-only\n---\n# Deep\nNested content the form cannot edit.', hash: 'skill-nested-1-doc' }],
    ['skill:omp:planning', { content: '---\nname: planning\ndescription: Create an implementation plan.\nextra: engine-only\n---\n# Planning\nEngine metadata the form cannot edit.', hash: 'skill-omp-1-doc' }],
    ['skill:installed:visual-studio', { content: '---\nname: visual-studio\ndescription: Use Visual Studio integration safely.\n---\n# Visual Studio\nInstalled skill body for copying.', hash: 'skill-installed-1-doc' }],
    ['rule:project:csharp-style', { content: composeRule('csharp-style', 'C# conventions for this solution.', '# C# style\nFollow these conventions.'), hash: 'rule-1' }],
    ['rule:user:review-tone', { content: composeRule('review-tone', 'Keep review comments short.', '# Review tone\nBe brief.'), hash: 'rule-2' }],
    ['rule:project:legacy-rule', { content: '---\ndescription: "Legacy rule with custom keys."\ncustom: engine-only\n---\n# Legacy\nCustom frontmatter the form cannot edit.', hash: 'rule-3' }],
  ]);
  for (const row of pompSkills) bodies.set(`skill:pomp:${row.name}`, { content: `---\nname: ${row.name}\ndescription: ${row.description}\n---\n# ${row.name}\nBuilt-in skill body.`, hash: `skill-pomp-${row.name}-doc` });
  bodies.set('skill:project:api-design', { content: '---\nname: api-design\ndescription: Design a stable HTTP API before writing it.\n---\n# API design\nA copy of the catalog skill.', hash: 'skill-copy-1-doc' });
  let restartRequired = false; let revision = 1;
  const pendingDomains = new Set<ToolsDomain>();
  const catalogState = (): CatalogStatePayload => ({ entries: catalogEntries.map(entry => ({ ...structuredClone(entry), installed: entry.kind === 'mcp' ? entry.scopes.filter(scope => servers.some(server => server.catalogId === entry.id && server.scope === scope)) : [] })) });
  function snapshot(domain?: ToolsDomain) {
    if (!domain || domain === 'tools') emit({ type: 'tools/state', payload: structuredClone(tools) });
    if (!domain || domain === 'skills') emit({ type: 'skills/state', payload: structuredClone(skills) });
    if (!domain || domain === 'mcp') emit({ type: 'mcp/state', payload: { servers: structuredClone(servers), restartRequired } });
    if (!domain || domain === 'catalog') emit({ type: 'catalog/state', payload: catalogState() });
    if (!domain || domain === 'rules') emit({ type: 'rules/state', payload: structuredClone(rules) });
    if (!domain || domain === 'hooks') { const payload: HooksStatePayload = { hooks: structuredClone(hooks), diagnostics: [], policy: hooksPolicy }; emit({ type: 'hooks/state', payload }); }
  }
  function reply(domain: ToolsDomain, requestId: string, error?: string, output?: string, document?: ResourceDocument, skillImport?: SkillImportPreview, created?: MoveTarget) { emit({ type: `${domain}/reply`, payload: { requestId, ok: !error, error, output, document, skillImport, created } }); }
  function handle(message: { type: string; payload?: unknown }): boolean {
    if (!['tools/command', 'skills/command', 'mcp/command', 'catalog/command', 'rules/command', 'hooks/command'].includes(message.type)) return false;
    const domain = message.type.split('/')[0] as ToolsDomain;
    const command = message.payload as ToolsCommand | SkillsCommand | McpCommand | CatalogCommand | RulesCommand | HooksCommand;
    if (!command || typeof command.requestId !== 'string' || typeof command.action !== 'string') return true;
    if (pendingDomains.has(domain) || (options.busy?.() && domain !== 'rules' && command.action !== 'refresh')) { reply(domain, command.requestId, 'A previous request is still in progress.'); return true; }
    pendingDomains.add(domain);
    if (domain === 'tools') { tools = { ...tools, pending: true }; snapshot('tools'); }
    const namePattern = /^[a-z0-9-]{2,40}$/;
    function skillForm(content: string): ResourceForm | undefined {
      const match = /^---\r?\n([\s\S]*?)\r?\n---\r?\n([\s\S]*)$/.exec(content);
      if (!match) return undefined;
      const keys = match[1].split('\n').map(line => line.split(':')[0]?.trim()).filter(Boolean);
      if (!keys.length || keys.some(key => key !== 'name' && key !== 'description')) return undefined;
      const description = (/^description:\s*(.+)$/m.exec(match[1])?.[1] ?? '').trim();
      return { description, body: match[2] };
    }
    function readRule(content: string): { description: string; form?: ResourceForm } | undefined {
      const text = content.replace(/\r\n/g, '\n');
      const header = /^---\n([\s\S]*?)\n---(?:\n|$)/.exec(text);
      const body = csTrim(header ? text.slice(header[0].length) : text);
      if (!body || text.includes('\0') || (!header && text.startsWith('---\n')) || utf8Bytes(content) > RULE_BYTES) return undefined;
      if (!header) return { description: '', form: { description: '', body } };
      // Only the managed description is editable. Keep custom YAML intact in the whole-file editor.
      const lines = header[1].split('\n').filter(line => line.trim());
      const descriptions = lines.filter(line => line.startsWith('description:'));
      const scalar = descriptions[0]?.slice('description:'.length).trim() ?? '""';
      let description: string;
      if (scalar.startsWith('"')) {
        try { description = JSON.parse(scalar); } catch { return { description: '' }; }
      } else if (/^'(?:[^']|'')*'$/.test(scalar)) description = scalar.slice(1, -1).replace(/''/g, "'");
      else if (/^[\p{L}_]/u.test(scalar) && !scalar.includes(': ') && !/^(true|false|null)$/i.test(scalar)) description = scalar.replace(/\s+#.*$/, '');
      else return { description: '' };
      const custom = descriptions.length > 1 || description.length > 500 || /\p{Cc}/u.test(description)
        || (header[1].includes('#') && header[1] !== `description: ${jsonString(description)}`)
        || lines.some(line => !/^(description|alwaysApply|globs):|^ +- /.test(line));
      return custom ? { description } : { description, form: { description, body } };
    }
    setTimeout(() => {
      let error: string | undefined; let output: string | undefined; let document: ResourceDocument | undefined; let skillImport: SkillImportPreview | undefined;
      let created: MoveTarget | undefined;
      if (domain === 'tools') {
        const p = command as ToolsCommand;
        if (p.action === 'set') {
          if (!Array.isArray(p.active) || p.active.some(name => !tools.tools.some(tool => tool.name === name))) error = 'Unknown tool selection.';
          else tools = { ...tools, tools: tools.tools.map(tool => ({ ...tool, active: p.active!.includes(tool.name) })) };
        } else if (p.action === 'reset') tools = { ...tools, tools: tools.tools.map(tool => ({ ...tool, active: tool.defaultActive })) };
        else if (p.action === 'savePreset' || p.action === 'deletePreset') error = options.preset?.(p, tools.tools.map(tool => tool.name));
        tools = { ...tools, pending: false };
      } else if (domain === 'skills') {
        const p = command as SkillsCommand;
        const existing = skills.skills.find(skill => skill.name === p.name && (p.scope ? skill.source === p.scope : true));
        if (p.action === 'create') {
          if (!p.name || !namePattern.test(p.name) || !['project', 'user'].includes(p.scope ?? '')) error = 'Invalid skill name or scope.';
          else if (skills.skills.some(skill => skill.name === p.name && skill.source === p.scope)) error = 'The skill already exists.';
          else {
            const record = { name: p.name, source: p.scope!, description: p.description ?? '', file: `C:\\mock-${p.scope}\\.pomp\\skills\\${p.name}\\SKILL.md`, invocable: true, hash: `skill-${++revision}` };
            skills = { ...skills, skills: [...skills.skills, record] };
            bodies.set(`skill:${p.scope}:${p.name}`, { content: `---\nname: ${p.name}\ndescription: ${p.description ?? ''}\n---\n${p.body ?? '# Skill\nStarter body.'}`, hash: `skill-${revision}-doc` });
          }
        } else if (p.action === 'read') {
          const stored = existing ? bodies.get(`skill:${existing.source}:${existing.name}`) : undefined;
          if (!existing || !stored) error = 'Skill not found.';
          else if (!existing.file) error = 'This row has no file to read.';
          else document = { ...stored, form: skillForm(stored.content) };
        } else if (p.action === 'update') {
          const stored = existing ? bodies.get(`skill:${existing.source}:${existing.name}`) : undefined;
          if (!existing || !stored || (existing.source !== 'project' && existing.source !== 'user')) error = 'Skill not found.';
          else if (!p.expectedHash || stored.hash !== p.expectedHash) error = 'Skill hash conflict. Refresh first.';
          else {
            const content = p.content ?? (p.description !== undefined ? `---\nname: ${p.name}\ndescription: ${p.description}\n---\n${p.body ?? ''}` : stored.content);
            if (p.content && !/^---\r?\nname: /.test(p.content)) error = 'The declared name must stay the same.';
            else {
              const next = `skill-${++revision}-doc`;
              bodies.set(`skill:${existing.source}:${existing.name}`, { content, hash: next });
              if (p.description !== undefined) skills = { ...skills, skills: skills.skills.map(item => item === existing ? { ...item, description: p.description! } : item) };
              document = { content, hash: next };
            }
          }
        } else if (p.action === 'delete') {
          const skill = skills.skills.find(skill => skill.name === p.name && skill.source === p.scope);
          if (!skill || !['project', 'user'].includes(skill.source) || !p.expectedHash || skill.hash !== p.expectedHash) error = 'Skill hash conflict. Refresh first.';
          else skills = { ...skills, skills: skills.skills.filter(item => item !== skill) };
        } else if (p.action === 'enable' || p.action === 'disable') {
          // A switch is kept by name; switching on also switches on what the skill requires.
          const on = p.action === 'enable';
          const names = new Set([p.name ?? '']);
          if (on) for (const name of names) for (const required of skillRequires[name] ?? []) names.add(required);
          if (!skills.skills.some(skill => skill.name === p.name)) error = 'This skill is not in the list.';
          else skills = { ...skills, skills: skills.skills.map(skill => {
            if (!names.has(skill.name)) return skill;
            return { ...skill, enabled: on, overridden: true, invocable: on && (invocableWhenOn.get(`${skill.source}:${skill.name}`) ?? true) };
          }) };
        } else if (p.action === 'pick') skillImport = { ticket: `pick-${++revision}`, name: 'release-notes', description: 'Write release notes from the merged changes.', file: 'C:\\Downloads\\release-notes\\SKILL.md', files: 3, bytes: 5120 };
        else if (p.action === 'import') {
          if (!p.ticket?.startsWith('pick-') || !['project', 'user'].includes(p.scope ?? '')) error = 'Choose the file to import again.';
          else if (skills.skills.some(skill => skill.name === 'release-notes' && skill.source === p.scope)) error = 'A skill with this name already exists: release-notes.';
          else {
            skills = { ...skills, skills: [...skills.skills, { name: 'release-notes', source: p.scope!, description: 'Write release notes from the merged changes.', file: `C:\\mock-${p.scope}\\.pomp\\skills\\release-notes\\SKILL.md`, invocable: true, hash: `skill-${++revision}` }] };
            bodies.set(`skill:${p.scope}:release-notes`, { content: '---\nname: release-notes\ndescription: Write release notes from the merged changes.\n---\n# Release notes\n', hash: `skill-${revision}-doc` });
          }
        }
        else if (p.action === 'open' && !skills.skills.some(skill => skill.name === p.name && (!p.scope || skill.source === p.scope))) error = 'Skill not found.';
      } else if (domain === 'rules') {
        const p = command as RulesCommand;
        const existing = p.name ? rules.rules.find(rule => rule.name === p.name && (!p.scope || rule.scope === p.scope)) : undefined;
        const scope = `C:\\mock-${p.scope ?? 'project'}`;
        const key = (name?: string) => `rule:${p.scope ?? 'project'}:${name}`;
        if (p.mode !== undefined && !['disabled', 'pinned', 'auto'].includes(p.mode)) error = 'Invalid rule mode.';
        else if (p.action === 'create' || p.action === 'import') {
          if (!p.name || !RULE_NAME.test(p.name) || !['project', 'user'].includes(p.scope ?? '')) error = 'Invalid rule name or scope.';
          else if (p.moveRoot !== undefined && p.moveRoot !== options.root) error = 'The workspace changed.';
          else if (existing) error = 'The rule already exists.';
          else {
            const content = p.action === 'import' ? p.content ?? '' : composeRule(p.name, p.description ?? '', p.body ?? '');
            const parsed = readRule(content);
            if (!parsed) error = 'Invalid rule content.';
            else {
              const record: RuleInfo = { name: p.name, scope: p.scope!, file: `${scope}\\.pomp\\rules\\${p.name}.mdc`, hash: `rule-${++revision}`, description: parsed.description, mode: p.mode ?? 'auto' };
              rules.rules.push(record);
              if (p.moveRoot) created = { root: p.moveRoot, scope: record.scope, id: record.name, hash: record.hash };
              bodies.set(key(p.name), { content, hash: record.hash });
            }
          }
        } else if (p.action === 'read') {
          const stored = p.name ? bodies.get(key(p.name)) : undefined;
          if (!existing || !stored) error = 'Rule not found.';
          else document = { ...stored, form: readRule(stored.content)?.form };
        } else if (p.action === 'update') {
          const stored = p.name ? bodies.get(key(p.name)) : undefined;
          if (!existing || !stored) error = 'Rule not found.';
          else if (!p.expectedHash || stored.hash !== p.expectedHash) error = 'Rule hash conflict. Refresh first.';
          else if (p.content === undefined && !p.body?.trim()) error = 'The rule body is empty.';
          else {
            const content = p.content ?? composeRule(existing.name, p.description ?? '', p.body ?? '');
            const parsed = readRule(content);
            if (!parsed) error = 'Invalid rule content.';
            else {
              if (content !== stored.content) existing.hash = `rule-${++revision}-doc`;
              existing.description = parsed.description;
              if (p.mode) existing.mode = p.mode;
              bodies.set(key(p.name), { content, hash: existing.hash });
              document = { content, hash: existing.hash, form: parsed.form };
            }
          }
        } else if (p.action === 'setMode') {
          if (!existing || !p.expectedHash || existing.hash !== p.expectedHash) error = 'Rule hash conflict. Refresh first.';
          else if (!p.mode) error = 'Invalid rule mode.';
          else existing.mode = p.mode;
        } else if (p.action === 'delete') {
          if (p.forKnowledge && !options.knowledgeMatches(p.forKnowledge)) error = 'The destination knowledge changed.';
          else if (!existing || !p.expectedHash || existing.hash !== p.expectedHash) error = 'Rule hash conflict. Refresh first.';
          else { rules.rules = rules.rules.filter(item => item !== existing); bodies.delete(key(p.name)); }
        } else if (p.action === 'open') {
          if (!existing) error = 'Rule not found.';
        } else if (p.action !== 'refresh') error = 'Unknown rule command.';
      } else if (domain === 'hooks') {
        const p = command as HooksCommand;
        const draft = p.hook as HookDraft | undefined;
        const validDraft = (value?: HookDraft) => !!value && (value.event === 'onFileSave' || value.event === 'onBuild') && (value.description?.length ?? 0) <= 500 &&
          typeof value.glob === 'string' && value.glob.length > 0 && Number.isInteger(value.timeoutSeconds) && value.timeoutSeconds >= 1 && value.timeoutSeconds <= 3600 &&
          typeof value.script === 'string' && value.script.length >= 1 && value.script.length <= 6000;
        if (p.action === 'create') {
          if (!p.name || !namePattern.test(p.name) || !validDraft(draft)) error = 'Invalid hook name or content.';
          else if (hooks.some(hook => hook.id === p.name)) error = 'The hook already exists.';
          else hooks = [...hooks, { id: p.name!, name: p.name!, file: `C:\\workspace\\.pomp\\hooks\\${p.name}.md`, hash: `hook-${++revision}`, description: draft!.description, event: draft!.event, glob: draft!.glob, timeoutSeconds: draft!.timeoutSeconds, enabled: draft!.enabled, script: draft!.script }];
        } else if (p.action === 'update') {
          const existing = hooks.find(hook => hook.id === p.id);
          if (!existing || !validDraft(draft)) error = existing ? 'Invalid hook content.' : 'Hook not found.';
          else if (!p.expectedHash || existing.hash !== p.expectedHash) error = 'Hook hash conflict. Refresh first.';
          else hooks = hooks.map(item => item === existing ? { ...item, description: draft!.description, event: draft!.event, glob: draft!.glob, timeoutSeconds: draft!.timeoutSeconds, enabled: draft!.enabled, script: draft!.script, hash: `hook-${++revision}` } : item);
        } else if (p.action === 'setEnabled') {
          const existing = hooks.find(hook => hook.id === p.id);
          if (!existing || typeof p.enabled !== 'boolean') error = 'Hook not found.';
          else if (!p.expectedHash || existing.hash !== p.expectedHash) error = 'Hook hash conflict. Refresh first.';
          else hooks = hooks.map(item => item === existing ? { ...item, enabled: p.enabled!, hash: `hook-${++revision}` } : item);
        } else if (p.action === 'delete') {
          const existing = hooks.find(hook => hook.id === p.id);
          if (!existing || !p.expectedHash || existing.hash !== p.expectedHash) error = 'Hook hash conflict. Refresh first.';
          else hooks = hooks.filter(item => item !== existing);
        } else if (p.action === 'open' && !hooks.some(hook => hook.id === p.id)) error = 'Hook not found.';
      } else if (domain === 'catalog') {
        const p = command as CatalogCommand;
        if (p.action === 'install') {
          // The host's rules: create-only, MCP entries only, the entry's scopes, a secret value (or a required one) only in the user scope, required inputs filled.
          const entry = catalogEntries.find(item => item.id === p.id && item.kind === 'mcp');
          const inputs = p.inputs ?? {}; const secrets = entry?.inputs.filter(input => input.secret) ?? [];
          if (!entry) error = 'This catalog entry does not exist.';
          else if (!p.scope || !entry.scopes.includes(p.scope)) error = 'This entry cannot be installed into this scope.';
          else if (servers.some(server => server.name === entry.id && server.scope === p.scope)) error = 'This server name already exists.';
          else if (p.scope === 'project' && secrets.some(input => (inputs[input.key] ?? '').length > 0)) error = 'With a secret value this installs into the global scope only.';
          else if (p.scope === 'project' && secrets.some(input => input.required)) error = 'This needs a secret value, so it installs into the global scope only.';
          else if (entry.inputs.some(input => input.required && !(inputs[input.key] ?? ''))) error = 'A required input is empty.';
          else {
            servers = [...servers, { name: entry.id, scope: p.scope, enabled: false, hash: `mcp-${++revision}`, catalogId: entry.id, ...catalogServers[entry.id](inputs) }];
            restartRequired = true; snapshot('mcp');
          }
        } else if (p.action !== 'refresh') error = 'Unknown catalog action.';
      } else {
        const p = command as McpCommand;
        const index = servers.findIndex(server => server.name === p.name && server.scope === p.scope);
        const existing = servers[index];
        if (p.action === 'save') {
          if (!p.server?.name || !p.scope) error = 'Invalid MCP server.';
          else if (existing && p.expectedHash !== existing.hash) error = 'MCP hash conflict. Refresh first.';
          else {
            // A masked value keeps the stored one; there is nothing to keep for a name that is new.
            const unknownMask = (values?: Record<string, string>, stored?: Record<string, string>, header = false) => {
              const keys = new Set(Object.keys(stored ?? {}).map(key => header ? key.toLowerCase() : key));
              return Object.entries(values ?? {}).some(([name, value]) => value === MASKED_ENV && !keys.has(header ? name.toLowerCase() : name));
            };
            const server = { ...p.server, scope: p.scope, hash: `mcp-${++revision}`, catalogId: existing?.catalogId, env: p.server.env ? Object.fromEntries(Object.keys(p.server.env).map(name => [name, MASKED_ENV])) : undefined,
              headers: p.server.headers ? Object.fromEntries(Object.keys(p.server.headers).map(name => [name, MASKED_ENV])) : undefined };
            if (unknownMask(p.server.env, existing?.env) || unknownMask(p.server.headers, existing?.headers, true)) error = 'The value is invalid.';
            else {
              if (index < 0) servers = [...servers, server]; else servers = servers.map((item, position) => position === index ? server : item);
              restartRequired = true;
            }
          }
        } else if (['delete', 'enable', 'disable'].includes(p.action)) {
          if (!existing || !p.expectedHash || existing.hash !== p.expectedHash) error = 'MCP hash conflict. Refresh first.';
          else { servers = p.action === 'delete' ? servers.filter(item => item !== existing) : servers.map(item => item === existing ? { ...item, enabled: p.action === 'enable', hash: `mcp-${++revision}` } : item); restartRequired = true; }
        } else if (p.action === 'test') {
          if (!existing) error = 'MCP server not found.';
          else output = `MCP connection test: ${existing.name}\nTransport: ${existing.type}\nConnected successfully\n2 tools discovered\nEnvironment values: [redacted]\n${Array.from({ length: 18 }, (_, i) => `check ${i + 1}: passed`).join('\n')}`;
        } else if (p.action === 'restart') { restartRequired = false; tools = { ...tools, tools: tools.tools.map(tool => ({ ...tool, active: tool.defaultActive })) }; snapshot('tools'); }
      }
      pendingDomains.delete(domain); snapshot(domain);
      if (domain === 'mcp') snapshot('catalog');
      reply(domain, command.requestId, error, output, document, skillImport, created);
    }, options.delay ?? 220);
    return true;
  }
  return Object.assign(handle, { snapshot, enabledRules: () => rules.rules.filter(rule => rule.mode !== 'disabled').map(rule => ({ id: `${rule.scope}:${rule.name}`, name: rule.name })), setHooksPolicy(policy: HooksStatePayload['policy']) { hooksPolicy = policy; snapshot('hooks'); },
    ruleMatches: (target: MoveTarget): boolean => target.root === options.root && rules.rules.some(rule => rule.scope === target.scope && rule.name === target.id && rule.hash === target.hash),
    resetConversation(sessionId: string) { tools = { ...tools, sessionId, tools: tools.tools.map(tool => ({ ...tool, active: tool.defaultActive })) }; snapshot('tools'); snapshot('rules'); } });
}
