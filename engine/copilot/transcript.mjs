// Normalizes the Copilot CLI's on-disk session transcripts for the shared runtime.
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join, resolve } from "node:path";

// Reads the Copilot CLI's own session files (data\copilot\session-state\<id>\events.jsonl) and returns normalized events.
// This is the only place the shared runtime's history and recovery logic meets a vendor file format.
const SAFE_ID = /^[a-zA-Z0-9-]+$/;

function rawEvents(data, id) {
  if (!SAFE_ID.test(id ?? "")) return [];
  const path = join(data, "copilot", "session-state", id, "events.jsonl");
  if (!existsSync(path)) return [];
  return readFileSync(path, "utf8").split(/\r?\n/).flatMap(line => {
    if (!line.trim()) return [];
    try { return [JSON.parse(line)]; } catch { return []; }
  });
}

/**
 * Maps one raw Copilot CLI event to a normalized event.
 * @param {{type?:string,id?:string,timestamp?:string,data?:object}} event Raw events.jsonl entry.
 * @returns {object|null} Normalized start/user/assistant/idle event, or null for unhandled types.
 */
export function normalizeTranscriptEvent(event) {
  switch (event?.type) {
    case "session.start": return { type: "start", cwd: event.data?.context?.cwd, timestamp: event.timestamp };
    case "user.message": return { type: "user", id: event.id, text: event.data?.content, timestamp: event.timestamp };
    case "assistant.message": return { type: "assistant", id: event.id, text: event.data?.content, timestamp: event.timestamp, agentId: event.data?.agentId };
    case "session.idle": return { type: "idle", timestamp: event.timestamp };
    default: return null;
  }
}

/**
 * @param {string} data Data directory.
 * @param {string} id Session id.
 * @returns {object[]} Normalized events for the session (empty for an unsafe id or missing file).
 */
export function sessionEvents(data, id) {
  return rawEvents(data, id).flatMap(event => normalizeTranscriptEvent(event) ?? []);
}

/**
 * @param {string} data Data directory.
 * @param {string} id Session id.
 * @returns {boolean} True when the session has at least one parseable raw event on disk.
 */
export function hasSession(data, id) {
  return rawEvents(data, id).length > 0;
}

/**
 * Lists saved sessions whose start working directory is the given root.
 * @param {string} data Data directory.
 * @param {string} root Application root to match (case-insensitive).
 * @returns {{id:string,events:object[]}[]} Sessions sorted oldest to newest by last event timestamp.
 */
export function conversations(data, root) {
  const directory = join(data, "copilot", "session-state");
  if (!existsSync(directory)) return [];
  return readdirSync(directory, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && SAFE_ID.test(entry.name))
    .map(entry => {
      const raw = rawEvents(data, entry.name);
      return { id: entry.name, last: String(raw.at(-1)?.timestamp), events: raw.flatMap(event => normalizeTranscriptEvent(event) ?? []) };
    })
    .filter(session => {
      const cwd = session.events.find(e => e.type === "start")?.cwd;
      return cwd && resolve(cwd).toLowerCase() === resolve(root).toLowerCase();
    })
    .sort((a, b) => a.last.localeCompare(b.last))
    .map(({ id, events }) => ({ id, events }));
}
