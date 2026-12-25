// Windows UI Automation backend for local app control; each operation runs uia.ps1 in a short PowerShell process.
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { dirname, join } from "node:path";

const script = join(dirname(fileURLToPath(import.meta.url)), "uia.ps1");

// Windows UI Automation backend: one short PowerShell run per operation, arguments passed as an argument list (never through a shell).
/**
 * @param {{spawnFn?:Function, timeoutMs?:number}} [options] spawnFn is injectable for tests; the process is killed after timeoutMs.
 * @returns {{open:Function, read:Function, describe:Function, invoke:Function, type:Function}} Operations taking a process name
 *   (plus a control name, and text for type) and resolving to the JSON the script prints; reject on timeout, spawn error or unparseable output.
 */
export function uiaBackend({ spawnFn = spawn, timeoutMs = 20000 } = {}) {
  const run = (action, process, extra = {}) => new Promise((resolve, reject) => {
    const args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Action", action, "-Process", process];
    if (extra.name != null) args.push("-Name", extra.name);
    if (extra.text != null) args.push("-Text", extra.text);
    const child = spawnFn("powershell.exe", args, { windowsHide: true });
    let out = "";
    const timer = setTimeout(() => { child.kill(); reject(new Error("UI Automation timed out.")); }, timeoutMs);
    child.stdout.on("data", d => { out += d; });
    child.on("error", e => { clearTimeout(timer); reject(e); });
    child.on("exit", () => {
      clearTimeout(timer);
      try { resolve(JSON.parse(out.trim().split(/\r?\n/).pop())); } catch { reject(new Error("UI Automation returned no result.")); }
    });
  });
  return {
    open: app => run("open", app),
    read: app => run("read", app),
    describe: (app, name) => run("describe", app, { name }),
    invoke: (app, name) => run("invoke", app, { name }),
    type: (app, name, text) => run("type", app, { name, text })
  };
}
