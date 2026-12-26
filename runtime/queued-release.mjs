/* Queued release: when a release cannot be staged because another is still pending, the request is kept in data\updates\queued-release.json
   and staged automatically by the next runtime start (which happens when the pending release installs). */
import { existsSync, readFileSync, unlinkSync } from "node:fs";
import { join } from "node:path";
import { atomicJson } from "./continuity.mjs";

const file = root => join(root, "data", "updates", "queued-release.json");
const readJson = path => { try { return JSON.parse(readFileSync(path, "utf8")); } catch { return null; } };

/** Records a release to stage once the pending one has installed. @returns {{version: string, taskId?: string, queuedAt: string}} */
export function queueRelease(root, version, taskId) {
  const record = { version, taskId, queuedAt: new Date().toISOString() };
  atomicJson(file(root), record);
  return record;
}

/** @returns {object|null} The queued record, or null. */
export const queuedRelease = root => readJson(file(root));

/** @returns {string} The version that is running or was last installed ("" when unknown). */
export const runningVersion = root => readJson(join(root, "data", "app-status.json"))?.version ?? readJson(join(root, "data", "updates", "status.json"))?.version ?? "";

/**
 * Stages the queued release (same checks and real-engine proof as a normal stage) unless another release is still pending, and tells the supervisor what
 * installed and what staged. The record is removed before staging so a failure is reported once and never retried in a loop.
 * @param {string} root Project root.
 * @param {{stage: Function, notify: (text: string, id: string) => void, progress?: Function, running?: string, onStaged?: Function}} hooks `stage(root, progress)` is stageRelease.
 * @returns {Promise<"none"|"waiting"|"stale"|"staged"|"failed">}
 */
export async function processQueuedRelease(root, { stage, notify, progress = () => {}, running = runningVersion(root), onStaged }) {
  const queued = queuedRelease(root);
  if (!queued) return "none";
  if (existsSync(join(root, "data", "updates", "pending.json"))) return "waiting";
  unlinkSync(file(root));
  const id = `queued-release:${queued.version}:${queued.queuedAt}`;
  const head = `[release update]\nInstalled and running: ${running || "unknown"}. Queued release: ${queued.version}.`;
  if (running && running === queued.version) {
    notify(`${head}\nThe queued version is already running, so nothing was staged.`, id);
    return "stale";
  }
  try {
    const release = await stage(root, progress);
    onStaged?.(release);
    notify(`${head}\nStaged ${release.version} after the launch proof passed; the app installs it when idle.`, id);
    return "staged";
  } catch (error) {
    notify(`${head}\nStaging failed: ${String(error?.message ?? error).slice(0, 1500)}`, id);
    return "failed";
  }
}
