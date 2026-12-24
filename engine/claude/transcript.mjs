import { appendFileSync, existsSync, mkdirSync, readFileSync, readdirSync } from "node:fs";
import { join, resolve } from "node:path";

// myDot keeps its own small normalized transcript for each Claude session (data\claude\sessions\<id>.jsonl), so history,
// recovery and continuity never parse Claude Code's own session store. Only text turns are recorded.
const SAFE_ID = /^[a-zA-Z0-9-]+$/;
const directory = data => join(data, "claude", "sessions");
const file = (data, id) => join(directory(data), `${id}.jsonl`);

export function appendEvent(data, id, event) {
  if (!SAFE_ID.test(id ?? "")) return;
  mkdirSync(directory(data), { recursive: true });
  appendFileSync(file(data, id), JSON.stringify({ timestamp: new Date().toISOString(), ...event }) + "\n");
}

export function sessionEvents(data, id) {
  if (!SAFE_ID.test(id ?? "") || !existsSync(file(data, id))) return [];
  return readFileSync(file(data, id), "utf8").split(/\r?\n/).flatMap(line => {
    if (!line.trim()) return [];
    try { return [JSON.parse(line)]; } catch { return []; }
  });
}

export const hasSession = (data, id) => sessionEvents(data, id).length > 0;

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
