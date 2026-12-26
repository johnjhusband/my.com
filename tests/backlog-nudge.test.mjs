import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, writeFileSync, rmSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { openItems, shouldNudge, nudgeText, lastNudgeAt, recordNudge, NUDGE_INTERVAL_MS, CONVERSATION_QUIET_MS } from "../runtime/backlog-nudge.mjs";

test("only open items are listed and the tracked backlog file holds the seeded items", () => {
  const root = mkdtempSync(join(tmpdir(), "bl-"));
  try {
    assert.deepEqual(openItems(root), []);
    mkdirSync(join(root, "docs"));
    writeFileSync(join(root, "docs", "BACKLOG.json"), JSON.stringify({ items: [{ id: "a", title: "A", status: "open" }, { id: "b", title: "B", status: "done" }] }));
    assert.deepEqual(openItems(root).map(i => i.id), ["a"]);
    assert.match(nudgeText(openItems(root)), /^\[backlog\]\n.*\n1\. a: A\n.*Start the next item now/s);
    const text = nudgeText(openItems(root));
    assert.match(text, /lowest-risk default and starting \(rules 9 and 10\)/);
    assert.match(text, /Ask John only when the outcome truly cannot be defaulted/);
    assert.match(text, /Never reply to this turn with only a status or a repeated question: take a concrete step \(dispatch, resume or message a worker\)/);
    for (const id of ["B3-part2", "release-tags", "pin-dialog-cause", "gliner-settings-clickthrough", "source-prompt-accuracy"]) assert.ok(readFileSync(new URL("../docs/BACKLOG.json", import.meta.url), "utf8").includes(`"${id}"`), id);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("the nudge fires only when idle, with open items, at most every 30 minutes and not mid-conversation", () => {
  const now = 10_000_000_000;
  const base = { idle: true, open: 2, now, lastNudge: 0, lastUserAt: now - CONVERSATION_QUIET_MS };
  assert.equal(shouldNudge(base), true);
  assert.equal(shouldNudge({ ...base, idle: false }), false);
  assert.equal(shouldNudge({ ...base, open: 0 }), false);
  assert.equal(shouldNudge({ ...base, lastNudge: now - NUDGE_INTERVAL_MS + 1 }), false);
  assert.equal(shouldNudge({ ...base, lastNudge: now - NUDGE_INTERVAL_MS }), true);
  assert.equal(shouldNudge({ ...base, lastUserAt: now - CONVERSATION_QUIET_MS + 1 }), false);
});

test("the last nudge time persists and the host wires the nudge", () => {
  const root = mkdtempSync(join(tmpdir(), "bl-"));
  try {
    mkdirSync(join(root, "data"));
    assert.equal(lastNudgeAt(root), 0);
    recordNudge(root, 12345);
    assert.equal(lastNudgeAt(root), 12345);
    assert.match(readFileSync(new URL("../runtime/host.mjs", import.meta.url), "utf8"), /shouldNudge\(\{ idle[\s\S]*notify\(nudgeText\(items\)/);
  } finally { rmSync(root, { recursive: true, force: true }); }
});
