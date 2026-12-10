// Loopback fixture for tests/inline-editor.ps1. In a disposable VS profile configure this URL as
// a local OpenAI-compatible provider and select editor-fixture for POMP inline completions.
import { createServer } from 'node:http';

const port = Number(process.argv[2] || 43127);
const state = { requests: 0, finished: 0, cancelled: 0, hold: false };
const server = createServer(async (req, res) => {
  const json = value => { res.setHeader('content-type', 'application/json'); res.end(JSON.stringify(value)); };
  if (req.method === 'GET' && req.url === '/v1/models') return json({ data: [{ id: 'editor-fixture', context_length: 16000, max_output_tokens: 1024, reasoning_efforts: [] }] });
  if (req.method === 'GET' && req.url === '/state') return json(state);
  if (req.method === 'POST' && (req.url === '/hold' || req.url === '/resume')) { state.hold = req.url === '/hold'; return json(state); }
  if (req.method !== 'POST' || req.url !== '/v1/chat/completions') return res.writeHead(404).end();
  let body = ''; for await (const chunk of req) body += chunk;
  // This fixture is not a general model; don't retain/log editor text or answer for another document.
  if (!body.includes('POMP_INLINE_EDITOR_TEST')) return res.writeHead(400).end();
  state.requests++;
  res.writeHead(200, { 'content-type': 'text/event-stream' }); res.flushHeaders();
  if (state.hold) {
    const timeout = setTimeout(() => res.destroy(), 30000);
    res.once('close', () => { clearTimeout(timeout); state.cancelled++; });
    return;
  }
  function chunk(delta, finish_reason) {
    res.write('data: ' + JSON.stringify({ id: 'fixture', model: 'editor-fixture', object: 'chat.completion.chunk', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n');
  }
  chunk({ role: 'assistant', content: 'alpha beta\n// GHOST_TAIL' }, null); chunk({}, 'stop');
  res.end('data: [DONE]\n\n'); state.finished++;
});
server.listen(port, '127.0.0.1', () => console.log(`Editor test model: http://127.0.0.1:${port}/v1`));
