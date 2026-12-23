import { existsSync, readFileSync, readdirSync, openSync, writeFileSync, fsyncSync, closeSync, renameSync } from "node:fs";
import { join, resolve } from "node:path";
import { randomUUID } from "node:crypto";

export function atomicJson(path, value) {
  const file = openSync(path + ".tmp", "w");
  try { writeFileSync(file, JSON.stringify(value, null, 2)); fsyncSync(file); }
  finally { closeSync(file); }
  renameSync(path + ".tmp", path);
}

export function sessionEvents(data, id) {
  if (!/^[a-zA-Z0-9-]+$/.test(id ?? "")) return [];
  const path = join(data, "copilot", "session-state", id, "events.jsonl");
  if (!existsSync(path)) return [];
  const lines = readFileSync(path, "utf8").split(/\r?\n/);
  return lines.flatMap(line => {
    if (!line.trim()) return [];
    try { return [JSON.parse(line)]; } catch { return []; }
  });
}

export function conversations(data, root) {
  const directory = join(data, "copilot", "session-state");
  if (!existsSync(directory)) return [];
  return readdirSync(directory, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && /^[a-zA-Z0-9-]+$/.test(entry.name))
    .map(entry => ({ id: entry.name, events: sessionEvents(data, entry.name) }))
    .filter(session => {
      const cwd = session.events.find(e => e.type === "session.start")?.data?.context?.cwd;
      return cwd && resolve(cwd).toLowerCase() === resolve(root).toLowerCase();
    })
    .sort((a, b) => String(a.events.at(-1)?.timestamp).localeCompare(String(b.events.at(-1)?.timestamp)));
}

export function finishedTurn(events) {
  const lastUser = events.findLastIndex(e => e.type === "user.message");
  const idle = events.findLastIndex(e => e.type === "session.idle");
  if (lastUser < 0 || idle <= lastUser) return null;
  return events.slice(lastUser + 1, idle).findLast(e =>
    e.type === "assistant.message" && !e.data.agentId)?.data.content ?? null;
}

export class Continuity {
  constructor(data, root) {
    this.path = join(data, "continuity.json");
    const old = conversations(data, root);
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
    return conversations(data, root).flatMap(session => session.events.flatMap(event => {
      if (!["user.message", "assistant.message"].includes(event.type) || event.data.agentId) return [];
      const text = event.data.content;
      if (!text || /^\[(?:worker update|myDot recovery|myDot startup)\]/.test(text)) return [];
      const request = this.state.requests.find(r => r.messageId === event.id);
      return [{
        id: request ? `request:${request.id}` : `${session.id}:${event.id}`,
        who: event.type === "user.message" ? "You" : "myDot", text, timestamp: event.timestamp
      }];
    })).sort((a, b) => a.timestamp.localeCompare(b.timestamp));
  }
}
