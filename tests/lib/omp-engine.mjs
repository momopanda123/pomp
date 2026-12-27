// Locates the installed official omp executable for the tests that drive a real engine.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { watch } from 'node:fs/promises';
import { existsSync, statSync } from 'node:fs';
import { delimiter, join, resolve } from 'node:path';

// Match PompSessionOptions.EngineStartTimeout for cold profiles. RPCs after ready have their own shorter deadlines.
export const OMP_READY_MS = 90_000;
const NAMES = ['omp.exe', 'omp.cmd', 'omp.bat'];

function* candidates() {
  const { PATH, LOCALAPPDATA, USERPROFILE, APPDATA } = process.env;
  for (const entry of (PATH ?? '').split(delimiter)) {
    const dir = entry.trim().replace(/^"(.*)"$/, '$1');
    if (dir) for (const name of NAMES) yield join(dir, name);
  }
  if (LOCALAPPDATA) yield join(LOCALAPPDATA, 'omp', 'omp.exe');
  if (USERPROFILE) yield join(USERPROFILE, '.bun', 'bin', 'omp.exe');
  if (APPDATA) yield join(APPDATA, 'npm', 'omp.cmd');
}

/** The first existing file of POMP_TEST_ENGINE, PATH and the usual install folders; undefined when there is none. */
export function tryFindOmpEngine() {
  const configured = process.env.POMP_TEST_ENGINE;
  if (configured) {
    if (existsSync(configured) && statSync(configured).isFile()) return resolve(configured);
    throw new Error(`POMP_TEST_ENGINE does not point to an existing file: ${configured}`);
  }
  for (const path of candidates()) if (existsSync(path) && statSync(path).isFile()) return resolve(path);
}

/** As tryFindOmpEngine, but a missing engine is an error. */
export function findOmpEngine() {
  const engine = tryFindOmpEngine();
  if (!engine) throw new Error('Installed omp executable not found; set POMP_TEST_ENGINE or install omp.');
  return engine;
}

// As in local-server-api: the RPC client's exit does not close a detached daemon's working directory on Windows.
// Own this fixture's daemon from startup through close; never look up or terminate another instance.
export async function startOmpDaemon(engine, env) {
  const cwd = env.OMP_DAEMON_DIR;
  const changes = watch(cwd, { signal: AbortSignal.timeout(OMP_READY_MS) });
  const ready = (async () => {
    for await (const event of changes) if (event.filename === 'token') return;
  })();
  const daemon = spawn(engine, ['__omp_worker_daemon'], {
    cwd, env: { ...env, OMP_DAEMON_IDLE_GRACE_MS: '120000' }, windowsHide: true, stdio: 'ignore',
  });
  const closed = once(daemon, 'close');
  const stop = async () => {
    if (daemon.exitCode === null && daemon.signalCode === null) daemon.kill();
    await closed;
  };
  try {
    await Promise.race([ready, closed.then(([code]) => { throw new Error(`Private omp daemon exited before startup (${code})`); })]);
    return stop;
  } catch (error) {
    await stop();
    throw error;
  } finally {
    await changes.return();
  }
}
