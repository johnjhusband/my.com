/* Release launch proof: starts the staged build hidden in a throwaway root with the REAL Copilot engine and the real sign-in, and requires the
 * supervisor model to answer before a release may be staged. Never shows a window or modal and never registers the live app's global hotkeys. */
import { spawn, execFile } from "node:child_process";
import { promisify } from "node:util";
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, rmdirSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const execute = promisify(execFile);
const readJson = path => { try { return JSON.parse(readFileSync(path, "utf8")); } catch { return null; } };

/**
 * Reads the proof folder once and decides the outcome.
 * @param {string} temp Proof root.
 * @param {string} version Staged version.
 * @returns {{state:"passed"|"failed"|"waiting", reason?:string}} passed needs healthy.json and model-verified.json for the version;
 *   failed when the app wrote health-failure.json or reports a hard sign-in/model failure.
 */
export function readProof(temp, version) {
  const updates = join(temp, "data", "updates");
  const failure = readJson(join(updates, "health-failure.json"));
  if (failure?.version === version) return { state: "failed", reason: `the supervisor model did not answer (${failure.code}: ${failure.message})` };
  const status = readJson(join(temp, "data", "app-status.json"));
  const auth = status?.copilotAuth;
  if (auth && auth.signedIn === false) return { state: "failed", reason: `Copilot sign-in failed (${auth.status})` };
  const verified = readJson(join(updates, "model-verified.json"));
  const healthy = readJson(join(updates, "healthy.json"));
  if (verified?.version === version && healthy?.version === version) {
    if (status?.windowVisible === true) return { state: "failed", reason: "the proof build showed a window" };
    return { state: "passed" };
  }
  return { state: "waiting" };
}

/**
 * Writes the proof root's settings: shortcuts no one else uses (so no registration fails and no modal appears), no startup registration and a unique single-instance name.
 * @param {string} temp Proof root, with engine\copilot\edition.json already copied.
 * @param {string} liveData The real data folder, from which only the pinned-account file is copied.
 */
export function prepareProofRoot(temp, liveData) {
  const data = join(temp, "data");
  mkdirSync(join(data, "updates"), { recursive: true });
  const now = new Date().toISOString();
  writeFileSync(join(data, "startup-settings.json"), '{"enabled":false}');
  writeFileSync(join(data, "voice-settings.json"), '{"Enabled":false,"StopModifiers":7,"StopKey":135,"StopShortcut":"Ctrl+Alt+Shift+F24"}');
  writeFileSync(join(data, "settings.json"), '{"modifiers":7,"key":134,"shortcut":"Ctrl+Alt+Shift+F23"}');
  writeFileSync(join(data, "listening-settings.json"), JSON.stringify({ Privacy: true, PrivacyModifiers: 7, PrivacyKey: 133, ConsentAcknowledgedUtc: now }));
  const pin = join(liveData, "copilot-auth.json");
  if (existsSync(pin)) cpSync(pin, join(data, "copilot-auth.json"));
  const editionPath = join(temp, "engine", "copilot", "edition.json");
  const edition = JSON.parse(readFileSync(editionPath, "utf8"));
  const unique = Math.random().toString(36).slice(2);
  edition.singleInstance.mutex = `Local\\myDotProof${unique}`;
  edition.singleInstance.pipePrefix = `myDotProof${unique}`;
  edition.startupRegistryValue = "myDotProofTemp";
  writeFileSync(editionPath, JSON.stringify(edition, null, 2));
}

/**
 * Launches the staged build hidden with the real engine and waits until the supervisor model has answered.
 * @param {string} root Project root (runtime, engine, node_modules and the pinned-account file come from here).
 * @param {string} stage Staged build folder.
 * @param {string} version Version being staged.
 * @param {(label:string)=>void} progress Status callback.
 * @param {{signal?:AbortSignal, timeoutMs?:number}} [options] Abort signal and the wait limit (default 4 minutes).
 * @throws {Error} When the build exits, cannot sign in, the model does not answer, or the wait runs out. The proof process and folder are always removed.
 */
export async function runLaunchProof(root, stage, version, progress, { signal, timeoutMs = 240000 } = {}) {
  progress("Launching the staged build hidden with the real Copilot engine");
  const temp = mkdtempSync(join(tmpdir(), "mydot-proof-"));
  let child = null;
  let exited = null;
  try {
    cpSync(stage, join(temp, "app"), { recursive: true });
    cpSync(join(root, "runtime"), join(temp, "runtime"), { recursive: true });
    cpSync(join(root, "engine"), join(temp, "engine"), { recursive: true });
    cpSync(join(root, "package.json"), join(temp, "package.json"));
    symlinkSync(join(root, "node_modules"), join(temp, "node_modules"), "junction");
    prepareProofRoot(temp, join(root, "data"));
    const env = { ...process.env };
    delete env.MYDOT_ENGINE; // the real engine, never the scripted one
    child = spawn(join(temp, "app", "myDot.exe"), ["--root", temp, "--tray"], { env, windowsHide: true, stdio: "ignore" });
    child.on("exit", code => { exited = code ?? -1; });
    const deadline = Date.now() + timeoutMs;
    while (true) {
      signal?.throwIfAborted();
      await new Promise(resolve => setTimeout(resolve, 2000));
      const outcome = readProof(temp, version);
      if (outcome.state === "passed") { progress("Launch proof passed: the supervisor model answered"); return; }
      if (outcome.state === "failed") throw new Error(`Launch proof failed: ${outcome.reason}`);
      if (exited !== null) throw new Error(`Launch proof failed: the staged build exited (code ${exited}) before the supervisor model answered.`);
      if (Date.now() > deadline) {
        const status = readJson(join(temp, "data", "app-status.json"));
        throw new Error(`Launch proof failed: no supervisor model answer within ${Math.round(timeoutMs / 1000)} s (runtimeReady=${status?.runtimeReady}, copilotAuth=${status?.copilotAuth?.status}, modelCheck=${status?.modelCheck}).`);
      }
    }
  } finally {
    if (child?.pid) await execute("taskkill", ["/PID", String(child.pid), "/T", "/F"], { windowsHide: true }).catch(() => {});
    await new Promise(resolve => setTimeout(resolve, 1500));
    try { rmdirSync(join(temp, "node_modules")); } catch { /* link absent or already removed */ }
    rmSync(temp, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
  }
}
