// Tests the reply compliance checker (flagged phrasing) and that its log stores ids only.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { checkReply, logCompliance } from "../runtime/compliance.mjs";

test("a plain report passes", () => {
  assert.deepEqual(checkReply("The worker finished. Three files changed and the tests passed."), []);
});

test("instructions, trailing offers, apology and praise are flagged", () => {
  assert.ok(checkReply("The build is done. Say Court Anna now to test it.").includes("instructs-user"));
  assert.ok(checkReply("All done. Would you like me to continue?").includes("ends-with-offer-or-request"));
  assert.ok(checkReply("I'm sorry about that.").includes("apology"));
  assert.ok(checkReply("You're absolutely right.").includes("praise-or-agreement"));
});

test("code blocks are ignored and the log holds ids only", () => {
  assert.deepEqual(checkReply("Done.\n```\nlet me know\n```"), []);
  const dir = mkdtempSync(join(tmpdir(), "mydot-compliance-"));
  try {
    logCompliance(dir, "m1", ["apology"], new Date(0));
    logCompliance(dir, "m2", []);
    const text = readFileSync(join(dir, "compliance.jsonl"), "utf8");
    assert.equal(text.trim().split("\n").length, 1);
    assert.match(text, /"id":"m1"/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
