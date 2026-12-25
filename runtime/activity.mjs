/* Activity log: per-worker redacted JSONL activity trail (with rotation and tail reading) and stall/idle reporting. */
import { appendFileSync, existsSync, statSync, renameSync, openSync, readSync, closeSync, rmSync } from "node:fs";
import { join } from "node:path";

/** File name of a worker's activity log inside its workspace. */
export const ACTIVITY_FILE = "activity.jsonl";
/** Default idle time (seconds) after which an active worker is reported as possibly stalled. */
export const DEFAULT_STALL_SECONDS = 300;
const MAX_FILE = 2 * 1024 * 1024;
const TAIL_BYTES = 256 * 1024;
const ACTIVE_STATES = new Set(["starting", "running"]);

const secretPatterns = [
  [/\b(?:gh[pousr]_|github_pat_)[A-Za-z0-9_]{16,}/g, "[redacted-token]"],
  [/\bsk-[A-Za-z0-9_-]{16,}/g, "[redacted-token]"],
  [/\bAKIA[0-9A-Z]{16}\b/g, "[redacted-token]"],
  [/\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*/g, "[redacted-jwt]"],
  [/\bBearer\s+[A-Za-z0-9._~+\/=-]{12,}/gi, "Bearer [redacted]"],
  [/-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)/g, "[redacted-private-key]"],
  [/((?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|sas|sig|authorization)["']?\s*[:=]\s*["']?)[^\s"'&,;}]{4,}/gi, "$1[redacted]"],
  [/(\b(?:AccountKey|SharedAccessKey|Password)=)[^;\s"']+/gi, "$1[redacted]"]
];

/**
 * Masks common secret shapes (GitHub/OpenAI-style tokens, AWS keys, JWTs, bearer tokens, private keys, password/key assignments, connection-string keys).
 * @param {unknown} text Text to scrub (null becomes "").
 * @returns {string} Redacted string.
 */
export function redact(text) {
  let out = String(text ?? "");
  for (const [pattern, replacement] of secretPatterns) out = out.replace(pattern, replacement);
  return out;
}

/** Redacts, collapses whitespace and truncates to `limit` characters (ending with an ellipsis). */
function clip(text, limit) {
  const flat = redact(text).replace(/\s+/g, " ").trim();
  return flat.length > limit ? flat.slice(0, limit - 1) + "…" : flat;
}

/**
 * One-line, redacted, clipped (300 chars) summary of tool arguments: well-known keys (command, path, url, ...) when present, else the JSON.
 * @param {unknown} args Tool arguments.
 * @returns {string}
 */
export function describeArguments(args) {
  if (args == null) return "";
  if (typeof args !== "object") return clip(args, 300);
  const keys = ["command", "path", "filePath", "file_path", "pattern", "query", "url", "uri", "description", "prompt", "skill", "name"];
  const parts = keys.filter(k => args[k] != null && typeof args[k] !== "object").map(k => `${k}=${args[k]}`);
  return clip(parts.length ? parts.join(" ") : JSON.stringify(args), 300);
}

/**
 * One-line, redacted summary of a permission request: its kind plus the most specific target (command, file, path, url, tool or intention).
 * @param {object} request Permission request.
 * @returns {string}
 */
export function describePermission(request) {
  const kind = request?.kind ?? "unknown";
  const target = request?.fullCommandText ?? request?.fileName ?? request?.path ?? request?.url ?? request?.toolName ?? request?.intention ?? "";
  return clip(`${kind} ${target}`, 300);
}

/** Writes redacted activity entries to each task's workspace log and remembers the last entry time per task id (in memory). */
export class ActivityLog {
  constructor() {
    this.last = new Map();
  }
  /**
   * Appends an entry to `<task.workspace>\activity.jsonl`, rotating to activity.1.jsonl above 2 MB. Write errors are swallowed.
   * @param {{id: string, workspace: string}} task
   * @param {string} kind Entry kind.
   * @param {string} summary Text, redacted and clipped to 600 characters.
   * @param {object} [extra] Additional fields merged into the entry.
   * @returns {{t: string, kind: string, summary: string}} The entry.
   */
  record(task, kind, summary, extra = {}) {
    const entry = { t: new Date().toISOString(), kind, summary: clip(summary, 600), ...extra };
    this.last.set(task.id, entry.t);
    const path = join(task.workspace, ACTIVITY_FILE);
    try {
      if (existsSync(path) && statSync(path).size > MAX_FILE) {
        const old = join(task.workspace, "activity.1.jsonl");
        rmSync(old, { force: true });
        renameSync(path, old);
      }
      appendFileSync(path, JSON.stringify(entry) + "\n", "utf8");
    } catch { /* activity logging must never break the worker */ }
    return entry;
  }
  /** @param {{workspace: string}} task @param {number} [count] @returns {object[]} The latest entries from the task's log. */
  recent(task, count = 20) {
    return readTail(join(task.workspace, ACTIVITY_FILE), count);
  }
}

/**
 * Reads the last `count` (min 1) JSON lines from the final 256 KB of a file; unparsable lines are skipped.
 * @param {string} path JSONL file.
 * @param {number} count
 * @returns {object[]} Entries, or [] when the file is missing or unreadable.
 */
export function readTail(path, count) {
  try {
    if (!existsSync(path)) return [];
    const size = statSync(path).size;
    const length = Math.min(size, TAIL_BYTES);
    const buffer = Buffer.alloc(length);
    const fd = openSync(path, "r");
    try { readSync(fd, buffer, 0, length, size - length); } finally { closeSync(fd); }
    const lines = buffer.toString("utf8").split("\n");
    if (size > length) lines.shift();
    const entries = [];
    for (const line of lines) {
      if (!line.trim()) continue;
      try { entries.push(JSON.parse(line)); } catch { /* skip partial line */ }
    }
    return entries.slice(-Math.max(1, count));
  } catch { return []; }
}

/**
 * Summarizes a worker's liveness from its activity entries and task state.
 * @param {{state: string, updated?: string, created?: string, pendingTools?: object}} task
 * @param {Array<{t: string}>} entries Recent activity entries.
 * @param {number} [now] Current time in ms.
 * @param {number} [stalledAfterSeconds]
 * @returns {{lastActivityAt: string, idleSeconds: number, stalledAfterSeconds: number, possiblyStalled: boolean, waitingForApproval: boolean, toolsInFlight: unknown[], recent: object[]}}
 *   possiblyStalled is true only for "starting"/"running" tasks idle at least `stalledAfterSeconds`.
 */
export function activityReport(task, entries, now = Date.now(), stalledAfterSeconds = DEFAULT_STALL_SECONDS) {
  const lastAt = entries.at(-1)?.t ?? task.updated ?? task.created;
  const idleSeconds = Math.max(0, Math.round((now - Date.parse(lastAt)) / 1000));
  const active = ACTIVE_STATES.has(task.state);
  return {
    lastActivityAt: lastAt,
    idleSeconds,
    stalledAfterSeconds,
    possiblyStalled: active && idleSeconds >= stalledAfterSeconds,
    waitingForApproval: task.state === "awaiting-approval",
    toolsInFlight: Object.values(task.pendingTools ?? {}),
    recent: entries
  };
}

/** @param {number} value Requested count. @param {number} [fallback] Used when not finite. @returns {number} Integer clamped to 1-100. */
export function clampCount(value, fallback = 20) {
  const n = Number.isFinite(value) ? Math.floor(value) : fallback;
  return Math.min(100, Math.max(1, n));
}
