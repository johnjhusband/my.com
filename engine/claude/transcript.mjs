// Per-session normalized transcript store for the Claude engine (JSONL files under <data>\claude\sessions).
import { appendFileSync, existsSync, mkdirSync, readFileSync, readdirSync } from "node:fs";
import { join, resolve } from "node:path";

// myDot keeps its own small normalized transcript for each Claude session (data\claude\sessions\<id>.jsonl), so history,
// recovery and continuity never parse Claude Code's own session store. Only text turns are recorded.
const SAFE_ID = /^[a-zA-Z0-9-]+$/;
const directory = data => join(data, "claude", "sessions");
const file = (data, id) => join(directory(data), `${id}.jsonl`);

/**
 * Appends one timestamped event to a session's transcript, creating the folder as needed. Ignored for an unsafe id.
 * @param {string} data Data directory.
 * @param {string} id Session id.
 * @param {object} event Normalized event.
 * @returns {void}
 */
export function appendEvent(data, id, event) {
  if (!SAFE_ID.test(id ?? "")) return;
  mkdirSync(directory(data), { recursive: true });
  appendFileSync(file(data, id), JSON.stringify({ timestamp: new Date().toISOString(), ...event }) + "\n");
}

/**
 * @param {string} data Data directory.
 * @param {string} id Session id.
 * @returns {object[]} Recorded events (empty for an unsafe id or missing file; corrupt lines are skipped).
 */
export function sessionEvents(data, id) {
  if (!SAFE_ID.test(id ?? "") || !existsSync(file(data, id))) return [];
  return readFileSync(file(data, id), "utf8").split(/\r?\n/).flatMap(line => {
    if (!line.trim()) return [];
    try { return [JSON.parse(line)]; } catch { return []; }
  });
}

/** @param {string} data Data directory. @param {string} id Session id. @returns {boolean} True when the session has recorded events. */
export const hasSession = (data, id) => sessionEvents(data, id).length > 0;

/**
 * Lists saved sessions whose start working directory is the given root.
 * @param {string} data Data directory.
 * @param {string} root Application root to match (case-insensitive).
 * @returns {{id:string,events:object[]}[]} Sessions sorted oldest to newest by last event timestamp.
 */
export function conversations(data, root) {
  if (!existsSync(directory(data))) return [];
  return readdirSync(directory(data))
    .filter(name => name.endsWith(".jsonl") && SAFE_ID.test(name.slice(0, -6)))
    .map(name => {
      const id = name.slice(0, -6);
      const events = sessionEvents(data, id);
      return { id, last: String(events.at(-1)?.timestamp), events };
    })
    .filter(s => {
      const cwd = s.events.find(e => e.type === "start")?.cwd;
      return cwd && resolve(cwd).toLowerCase() === resolve(root).toLowerCase();
    })
    .sort((a, b) => a.last.localeCompare(b.last))
    .map(({ id, events }) => ({ id, events }));
}
