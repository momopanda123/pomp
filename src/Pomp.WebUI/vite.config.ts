import react from '@vitejs/plugin-react';
import { defineConfig, type Plugin } from 'vite';

// index.html ships a strict CSP <meta>; the production bundle works under it unchanged. The dev server additionally
// needs inline scripts (React Refresh preamble) and a WebSocket (HMR), so the tag is relaxed for `vite dev` only.
function devCsp(): Plugin {
  const devPolicy =
    "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
    "script-src 'self' 'unsafe-inline'; connect-src 'self' ws://localhost:* ws://127.0.0.1:*";
  return {
    name: 'pomp-dev-csp',
    apply: 'serve',
    transformIndexHtml: {
      order: 'post',
      handler: (html) =>
        html.replace(/(<meta http-equiv="Content-Security-Policy" content=")[^"]*(")/, `$1${devPolicy}$2`),
    },
  };
}

// @mermaid-js/parser ships Langium and all generated diagram grammars in one prebundled
// module. Restore the source boundary so both parts stay lazy and can be cached separately.
function splitDiagramParser(): Plugin {
  const bindings = [
    '__name', 'lib_exports', 'createDefaultCoreModule', 'createDefaultSharedCoreModule', 'inject',
    'EmptyFileSystem', 'AbstractAstReflection', 'loadGrammarFromJson', 'DefaultTokenBuilder', 'DefaultValueConverter',
  ].join(', ');
  return {
    name: 'pomp-diagram-parser',
    apply: 'build',
    transform: {
      filter: { id: /\/@mermaid-js\/parser\/dist\/chunks\/mermaid-parser\.core\/[^/]+\.mjs(?:\?langium)?$/ },
      handler(code, id) {
        const boundary = code.indexOf('// src/language/generated/ast.ts');
        if (boundary < 0) return;
        if (id.endsWith('?langium')) return `${code.slice(0, boundary)}\nexport { ${bindings} };`;
        const file = id.slice(id.lastIndexOf('/') + 1);
        return `import { ${bindings} } from "./${file}?langium";\n${code.slice(boundary)}`;
      },
    },
  };
}

export default defineConfig({
  // Relative asset URLs: the page is served from a mapped local folder (https://pomp.example/index.html).
  base: './',
  plugins: [react(), devCsp(), splitDiagramParser()],
  server: { host: '127.0.0.1', port: 5173 },
  preview: { host: '127.0.0.1', port: 4173 },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    sourcemap: false,
    cssCodeSplit: false,
    modulePreload: { polyfill: false },
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            { name: 'diagram-runtime', test: /\?langium$/ },
            { name: 'react', test: /node_modules[\\/](?:react|react-dom|scheduler)[\\/]/ },
            { name: 'translations', test: /[\\/]src[\\/](?:i18n|conversationI18n|i18n[\\/]\w+)\.ts$/ },
            { name: 'session', test: /[\\/]src[\\/]state\.ts$/ },
            { name: 'agents', test: /[\\/]components[\\/]AgentsPanel\.tsx$/ },
            { name: 'tools', test: /[\\/]components[\\/]tools[\\/]ToolsTab\.tsx$/ },
            { name: 'composer', test: /[\\/]components[\\/]Composer\.tsx$/ },
          ],
        },
      },
    },
  },
});
