import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, rmSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { checkSupervisorReply, logReplyCheck, describeViolations } from "../runtime/reply-check.mjs";

const ids = text => checkSupervisorReply(text).map(v => v.id);

test("a compliant reply has no violations", () => {
  assert.deepEqual(ids("> **COPILOT:** **Done. The release is staged.**\n>\n> **Code is untouched.**"), []);
  assert.deepEqual(ids("> **Done.**\n```js\nconst a = 1; // not prose?\n```"), []);
  assert.deepEqual(ids(""), []);
  assert.deepEqual(ids(undefined), []);
});

test("voice rules: praise and apology", () => {
  assert.deepEqual(ids("> **You're right, good catch.**"), ["praise"]);
  assert.deepEqual(ids("> **Sorry, my mistake.**"), ["apology"]);
});

test("ending rules: question, offer and the question-card tool", () => {
  assert.deepEqual(ids("> **Done. Anything else?**"), ["ends-with-question"]);
  assert.deepEqual(ids("> **Done. Let me know if you want more.**"), ["ends-with-offer"]);
  assert.deepEqual(ids("> **Would you like it now? It is done.**"), []);
  assert.ok(ids("> **I used m_ask_user.**").includes("question-card"));
});

test("formatting rules: blockquote, bold and label", () => {
  assert.deepEqual(ids("> **Fine.**\nplain line"), ["not-blockquoted"]);
  assert.deepEqual(ids("> **Fine."), ["unclosed-bold"]);
  assert.deepEqual(ids("> **COPILOT:** **a**\n> **COPILOT:** **b**"), ["repeated-label"]);
});

test("the log holds rule ids only and the message names them", () => {
  const dir = mkdtempSync(join(tmpdir(), "rc-"));
  try {
    const v = checkSupervisorReply("> **Sorry. Anything else?**");
    logReplyCheck(join(dir, "x", "log.jsonl"), "user", v);
    const line = readFileSync(join(dir, "x", "log.jsonl"), "utf8");
    assert.match(line, /"rules":\["apology","ends-with-question"\]/);
    assert.ok(!line.includes("Sorry"));
    assert.match(describeViolations(v), /apology \(rule 7\), ends-with-question \(rule 9\)/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("the host flags without rewriting", () => {
  const host = readFileSync(new URL("../runtime/host.mjs", import.meta.url), "utf8");
  assert.match(host, /checkSupervisorReply\(reply\?\.text\)[\s\S]*emit\(\{ type: "reply-check"/);
  assert.match(host, /emit\(\{ type: "reply-checked", rules: broken\.map\(v => v\.id\) \}\)/);
});
