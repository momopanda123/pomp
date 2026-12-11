import { existsSync, readdirSync } from "node:fs";
import { rm } from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";

export function chromePath() {
  const candidates = [process.env.CHROME_PATH];
  let cache, binaries;
  if (process.platform === "win32") {
    for (const dir of [process.env.ProgramFiles, process.env["ProgramFiles(x86)"], process.env.LOCALAPPDATA]) {
      if (dir) candidates.push(join(dir, "Google/Chrome/Application/chrome.exe"), join(dir, "Microsoft/Edge/Application/msedge.exe"));
    }
    cache = process.env.LOCALAPPDATA && join(process.env.LOCALAPPDATA, "ms-playwright");
    binaries = ["chrome-win64/chrome.exe", "chrome-win/chrome.exe"];
  } else if (process.platform === "darwin") {
    candidates.push("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Chromium.app/Contents/MacOS/Chromium", "/Applications/Google Chrome Canary.app/Contents/MacOS/Google Chrome Canary");
    cache = join(homedir(), "Library/Caches/ms-playwright");
    binaries = ["chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing", "chrome-mac/Chromium.app/Contents/MacOS/Chromium"];
  } else {
    candidates.push("/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser");
    cache = join(homedir(), ".cache/ms-playwright");
    binaries = ["chrome-linux64/chrome", "chrome-linux/chrome"];
  }
  const installed = candidates.find(path => path && existsSync(path));
  if (installed) return installed;
  cache = process.env.PLAYWRIGHT_BROWSERS_PATH || cache;
  if (cache && existsSync(cache)) {
    for (const dir of readdirSync(cache).sort().reverse()) for (const binary of binaries) {
      const path = join(cache, dir, binary);
      if (existsSync(path)) return path;
    }
  }
  throw new Error("No Chrome found. Set CHROME_PATH to a Chrome or Chromium binary.");
}

export async function closeChrome(chrome, profile, socket) {
  if (chrome.pid && chrome.exitCode === null && chrome.signalCode === null) {
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    const timer = setTimeout(() => chrome.kill("SIGKILL"), 2500);
    try {
      if (socket?.readyState === 1) socket.send(JSON.stringify({ id: 0, method: "Browser.close" }));
      else chrome.kill("SIGKILL");
      await exited;
    } finally {
      clearTimeout(timer);
    }
  }
  socket?.close();
  await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}

export async function navigate(send, socket, url) {
  let loaded;
  const load = new Promise(resolve => { loaded = resolve; });
  const onEvent = event => {
    if (JSON.parse(event.data).method === "Page.loadEventFired") loaded();
  };
  socket.addEventListener("message", onEvent);
  let timer;
  try {
    const navigation = await send("Page.navigate", { url });
    const error = navigation.error?.message || navigation.result?.errorText;
    if (error) throw new Error(`Navigation failed: ${error}`);
    await Promise.race([load, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(`Page did not load: ${url}`)), 15000);
    })]);
  } finally {
    clearTimeout(timer);
    socket.removeEventListener("message", onEvent);
  }
}

export async function chromePort(chrome, profile) {
  try {
    return await new Promise((done, fail) => {
      let text = "";
      const clean = () => {
        clearTimeout(timer);
        chrome.stderr.off("data", data);
        chrome.off("error", error);
        chrome.off("exit", exited);
      };
      const error = (cause) => {
        clean();
        fail(cause);
      };
      const exited = (code, signal) => error(new Error(`Chrome exited before startup: ${code ?? signal}`));
      const data = (chunk) => {
        text += chunk;
        const match = text.match(/DevTools listening on ws:\/\/[^:]+:(\d+)\//);
        if (match) {
          clean();
          done(Number(match[1]));
        }
      };
      const timer = setTimeout(() => error(new Error("Chrome did not start")), 20000);
      chrome.stderr.on("data", data);
      chrome.on("error", error);
      chrome.on("exit", exited);
    });
  } catch (error) {
    await closeChrome(chrome, profile);
    throw error;
  }
}
