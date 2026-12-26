/* Backlog nudge: plain deterministic code (no model) that tells an idle supervisor to start the next open backlog item.
   Open items live in docs\BACKLOG.json: {"items":[{"id","title","status":"open"|"done","detail"}]}. */
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { atomicJson } from "./continuity.mjs";

export const NUDGE_INTERVAL_MS = 30 * 60 * 1000;
export const CONVERSATION_QUIET_MS = 10 * 60 * 1000;

/** @returns {Array<{id: string, title: string, detail?: string}>} Items whose status is "open"; [] when the file is missing or unreadable. */
export function openItems(root) {
  try {
    const items = JSON.parse(readFileSync(join(root, "docs", "BACKLOG.json"), "utf8")).items;
    return Array.isArray(items) ? items.filter(i => i?.status === "open" && i.id && i.title) : [];
  } catch { return []; }
}

/**
 * Decides whether to nudge now.
 * @param {{idle: boolean, open: number, now: number, lastNudge: number, lastUserAt: number}} state `idle` means the supervisor, all workers, pending requests and any pending release are idle.
 * @returns {boolean} True when idle with open items, not nudged in the last 30 minutes and the user has been quiet for 10 minutes.
 */
export function shouldNudge({ idle, open, now, lastNudge, lastUserAt }) {
  return idle && open > 0 && now - lastNudge >= NUDGE_INTERVAL_MS && now - lastUserAt >= CONVERSATION_QUIET_MS;
}

/** @returns {string} The [backlog] turn text. */
export function nudgeText(items) {
  const list = items.map((i, n) => `${n + 1}. ${i.id}: ${i.title}${i.detail ? ` - ${i.detail}` : ""}`).join("\n");
  return `[backlog]\nOpen approved work items (docs\\BACKLOG.json):\n${list}\nYou are idle. Start the next item now (item 1 unless a blocker prevents it): dispatch, resume or message the worker that owns it, then report progress. Mark an item done in docs\\BACKLOG.json when finished.\nRoutine decisions are made by choosing the lowest-risk default and starting (rules 9 and 10). Ask John only when the outcome truly cannot be defaulted. Never reply to this turn with only a status or a repeated question: take a concrete step (dispatch, resume or message a worker) in this turn.`;
}

const stateFile = root => join(root, "data", "backlog-nudge.json");
/** @returns {number} Epoch ms of the last nudge (0 when never). */
export function lastNudgeAt(root) { try { return Number(JSON.parse(readFileSync(stateFile(root), "utf8")).at) || 0; } catch { return 0; } }
/** Records that a nudge was sent at `now`. */
export function recordNudge(root, now) { atomicJson(stateFile(root), { at: now }); }
