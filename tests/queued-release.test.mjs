import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, writeFileSync, existsSync, rmSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { queueRelease, queuedRelease, processQueuedRelease, announceRelease, isNewer } from "../runtime/queued-release.mjs";

const rig = () => {
  const root = mkdtempSync(join(tmpdir(), "qr-"));
  mkdirSync(join(root, "data", "updates"), { recursive: true });
  const sent = [];
  return { root, sent, notify: (text, id) => sent.push({ text, id }) };
};

test("a queued release waits while another is pending, then stages once and tells the supervisor", async () => {
  const { root, sent, notify } = rig();
  try {
    queueRelease(root, "1.2.4", "t1");
    writeFileSync(join(root, "data", "updates", "pending.json"), "{}");
    let staged = 0;
    const stage = async () => { staged++; return { version: "1.2.4" }; };
    assert.equal(await processQueuedRelease(root, { stage, notify, running: "1.2.2" }), "waiting");
    assert.equal(staged, 0);
    assert.ok(queuedRelease(root));
    rmSync(join(root, "data", "updates", "pending.json"));
    let onStaged;
    assert.equal(await processQueuedRelease(root, { stage, notify, running: "1.2.3", onStaged: r => (onStaged = r) }), "staged");
    assert.equal(staged, 1);
    assert.equal(onStaged.version, "1.2.4");
    assert.equal(queuedRelease(root), null);
    assert.match(sent[0].text, /Installed and running: 1\.2\.3.*Queued release: 1\.2\.4.*Staged 1\.2\.4/s);
    assert.equal(await processQueuedRelease(root, { stage, notify, running: "1.2.3" }), "none");
    assert.equal(staged, 1);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("a failed or already-running queued release is reported once and not retried", async () => {
  const { root, sent, notify } = rig();
  try {
    queueRelease(root, "2.0.0");
    assert.equal(await processQueuedRelease(root, { stage: async () => { throw new Error("proof failed"); }, notify, running: "1.9.0" }), "failed");
    assert.match(sent[0].text, /Staging failed: proof failed/);
    assert.equal(queuedRelease(root), null);
    queueRelease(root, "2.0.0");
    assert.equal(await processQueuedRelease(root, { stage: async () => assert.fail("must not stage"), notify, running: "2.0.0" }), "stale");
    assert.match(sent[1].text, /already running/);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("startup announces the installed version and a built-but-unstaged release once, and stays quiet when pending or queued", () => {
  const { root, sent, notify } = rig();
  try {
    writeFileSync(join(root, "package.json"), JSON.stringify({ version: "1.10.0" }));
    assert.equal(announceRelease(root, { notify, running: "1.9.0" }), "sent");
    assert.match(sent[0].text, /Installed and running: 1\.9\.0.*1\.10\.0.*not staged.*update_mydot/s);
    assert.equal(announceRelease(root, { notify, running: "1.9.0" }), "none");
    writeFileSync(join(root, "data", "updates", "pending.json"), "{}");
    assert.equal(announceRelease(root, { notify, running: "1.8.0" }), "none");
    rmSync(join(root, "data", "updates", "pending.json"));
    queueRelease(root, "1.10.0");
    assert.equal(announceRelease(root, { notify, running: "1.8.0" }), "none");
    rmSync(join(root, "data", "updates", "queued-release.json"));
    writeFileSync(join(root, "package.json"), JSON.stringify({ version: "1.9.0" }));
    assert.equal(announceRelease(root, { notify, running: "1.9.0" }), "sent");
    assert.match(sent[1].text, /No built release is waiting/);
    assert.equal(announceRelease(root, { notify, running: "1.9.0" }), "none");
    assert.ok(isNewer("0.17.10", "0.17.9") && !isNewer("0.17.4", "0.17.4"));
    assert.match(readFileSync(new URL("../runtime/host.mjs", import.meta.url), "utf8"), /announceRelease\(root,/);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("the host queues instead of failing when a release is pending and stages the queue at start", () => {
  const source = readFileSync(new URL("../runtime/host.mjs", import.meta.url), "utf8");
  assert.match(source, /if \(existsSync\(pendingManifest\)\) \{[\s\S]*queueRelease\(root, version, task\.id\)/);
  assert.match(source, /processQueuedRelease\(root,/);
});
