import { existsSync, readFileSync, openSync, writeFileSync, fsyncSync, closeSync, renameSync } from "node:fs";
import { join } from "node:path";
import { randomUUID } from "node:crypto";

export function atomicJson(path, value) {
  const file = openSync(path + ".tmp", "w");
  try { writeFileSync(file, JSON.stringify(value, null, 2)); fsyncSync(file); }
  finally { closeSync(file); }
  renameSync(path + ".tmp", path);
}

// Neutral over engines: `transcripts` ({conversations, sessionEvents}) comes from the engine and yields normalized
// events ({type:"user"|"assistant"|"idle"|"start", id, text, timestamp, agentId?}).
export const noTranscripts = { conversations: () => [], sessionEvents: () => [] };

export function finishedTurn(events) {
  const lastUser = events.findLastIndex(e => e.type === "user");
  const idle = events.findLastIndex(e => e.type === "idle");
  if (lastUser < 0 || idle <= lastUser) return null;
  return events.slice(lastUser + 1, idle).findLast(e =>
    e.type === "assistant" && !e.agentId)?.text ?? null;
}

export class Continuity {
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
  save() { atomicJson(this.path, this.state); }
  accept(text, id = randomUUID(), kind = "user", attachments = []) {
    const existing = this.state.requests.find(r => r.id === id);
    if (existing) return existing;
    const request = { id, kind, text, state: "queued", created: new Date().toISOString(), ...(attachments.length ? { attachments } : {}) };
    this.state.requests.push(request);
    this.save();
    return request;
  }
  pending() { return this.state.requests.filter(r => ["queued", "running"].includes(r.state)); }
  update(request, patch) { Object.assign(request, patch); this.save(); }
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
