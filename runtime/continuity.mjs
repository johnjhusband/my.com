/* Continuity: durable request queue and supervisor-session pointer (data\continuity.json), plus chat history rebuilt from engine transcripts. */
import { existsSync, readFileSync, openSync, writeFileSync, fsyncSync, closeSync, renameSync } from "node:fs";
import { join } from "node:path";
import { randomUUID } from "node:crypto";

/**
 * Writes JSON atomically: writes and fsyncs `<path>.tmp`, then renames it over `path`.
 * @param {string} path Destination file.
 * @param {unknown} value JSON-serializable value (pretty-printed).
 * @returns {void}
 */
export function atomicJson(path, value) {
  const file = openSync(path + ".tmp", "w");
  try { writeFileSync(file, JSON.stringify(value, null, 2)); fsyncSync(file); }
  finally { closeSync(file); }
  renameSync(path + ".tmp", path);
}

// Neutral over engines: `transcripts` ({conversations, sessionEvents}) comes from the engine and yields normalized
// events ({type:"user"|"assistant"|"idle"|"start", id, text, timestamp, agentId?}).
export const noTranscripts = { conversations: () => [], sessionEvents: () => [] };

/**
 * Text of the last top-level assistant message after the most recent user event, if that turn has ended in an idle event.
 * @param {Array<{type: string, text?: string, agentId?: string}>} events Normalized events.
 * @returns {string|null} Final reply text, or null when the last turn is unfinished or has no assistant text.
 */
export function finishedTurn(events) {
  const lastUser = events.findLastIndex(e => e.type === "user");
  const idle = events.findLastIndex(e => e.type === "idle");
  if (lastUser < 0 || idle <= lastUser) return null;
  return events.slice(lastUser + 1, idle).findLast(e =>
    e.type === "assistant" && !e.agentId)?.text ?? null;
}

/**
 * Persistent state {supervisorId, requests[]} saved after every change. Requests have id, kind, text, state
 * ("queued"|"running"|...), created, optional attachments and other patched fields.
 */
export class Continuity {
  /**
   * Loads continuity.json from `data` (or seeds supervisorId from the latest engine conversation) and saves it.
   * @param {string} data Data directory.
   * @param {string} root Project root passed to the transcript reader.
   * @param {{conversations: Function, sessionEvents: Function}} [transcripts] Engine transcript reader.
   * @throws {Error} When saved state has no requests array (refuses to overwrite it).
   */
  constructor(data, root, transcripts = noTranscripts) {
    this.transcripts = transcripts;
    this.path = join(data, "continuity.json");
    const old = transcripts.conversations(data, root);
    this.state = existsSync(this.path)
      ? JSON.parse(readFileSync(this.path, "utf8"))
      : { supervisorId: old.at(-1)?.id ?? null, requests: [] };
    if (!Array.isArray(this.state.requests)) throw new Error("Invalid continuity state; refusing to discard saved requests.");
    this.save();
  }
  /** Persists the current state atomically. */
  save() { atomicJson(this.path, this.state); }
  /**
   * Queues a request, idempotent by id: an existing request with the same id is returned unchanged.
   * @param {string} text Request text.
   * @param {string} [id] Request id (random UUID by default).
   * @param {string} [kind] Request kind.
   * @param {Array} [attachments] Attachments, stored only when non-empty.
   * @returns {object} The new or existing request.
   */
  accept(text, id = randomUUID(), kind = "user", attachments = []) {
    const existing = this.state.requests.find(r => r.id === id);
    if (existing) return existing;
    const request = { id, kind, text, state: "queued", created: new Date().toISOString(), ...(attachments.length ? { attachments } : {}) };
    this.state.requests.push(request);
    this.save();
    return request;
  }
  /** @returns {object[]} Requests still in the "queued" or "running" state. */
  pending() { return this.state.requests.filter(r => ["queued", "running"].includes(r.state)); }
  /**
   * Merges `patch` into a request and saves.
   * @param {object} request A request from this state.
   * @param {object} patch Fields to assign.
   */
  update(request, patch) { Object.assign(request, patch); this.save(); }
  /**
   * Chat history from engine conversations: top-level user/assistant messages (internal "[worker update]", "[myDot recovery]",
   * "[myDot startup]" messages excluded), sorted by timestamp.
   * @param {string} data Data directory.
   * @param {string} root Project root.
   * @returns {Array<{id: string, who: "You"|"myDot", text: string, timestamp: string}>} Ids are `request:<id>` when matched to a saved request.
   */
  history(data, root) {
    return this.transcripts.conversations(data, root).flatMap(session => session.events.flatMap(event => {
      if (!["user", "assistant"].includes(event.type) || event.agentId) return [];
      const text = event.text;
      if (!text || /^\[(?:worker update|myDot recovery|myDot startup)\]/.test(text)) return [];
      const request = this.state.requests.find(r => r.messageId === event.id);
      return [{
        id: request ? `request:${request.id}` : `${session.id}:${event.id}`,
        who: event.type === "user" ? "You" : "myDot", text, timestamp: event.timestamp
      }];
    })).sort((a, b) => a.timestamp.localeCompare(b.timestamp));
  }
}
