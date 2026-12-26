// Tests the supervisor-model check (classification, engine check, fake engine) and the release launch-proof decision logic.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { classifyModelFailure, checkSupervisorModel } from "../engine/copilot/model-check.mjs";
import { createEngine as createFake } from "../engine/fake/index.mjs";
import { readProof, prepareProofRoot } from "../runtime/launch-proof.mjs";

const fakeEngine = (behaviour, closed = { n: 0 }) => ({
  async createSession(spec) {
    return {
      async sendAndWait() { return behaviour(spec); },
      async close() { closed.n++; }
    };
  }
});

test("the exact failure that lost the model is classified as a hard model failure", () => {
  const verdict = classifyModelFailure(new Error('Execution failed: Model "claude-sonnet-5.5" is not available.'));
  assert.equal(verdict.ok, false);
  assert.equal(verdict.code, "model-unavailable");
  assert.equal(verdict.hard, true);
  assert.match(verdict.message, /not available/);
  for (const text of ["Request timed out", "ECONNRESET", "socket hang up"]) assert.equal(classifyModelFailure(text).hard, false, text);
});

test("model check passes on a reply, fails hard when the model is unavailable, and always closes the session", async () => {
  const closed = { n: 0 };
  let spec;
  const ok = await checkSupervisorModel(fakeEngine(s => { spec = s; return { text: "OK" }; }, closed), { cwd: "x", system: "s" });
  assert.equal(ok.ok, true);
  assert.equal(spec.builtins, "none");
  assert.deepEqual(spec.tools, []);
  assert.equal((await spec.onPermission({})).allow, false);
  const bad = await checkSupervisorModel(fakeEngine(() => { throw new Error('Model "m" is not available.'); }, closed), { cwd: "x", system: "s" });
  assert.deepEqual([bad.ok, bad.code, bad.hard], [false, "model-unavailable", true]);
  const empty = await checkSupervisorModel(fakeEngine(() => ({ text: "  " }), closed), { cwd: "x", system: "s" });
  assert.deepEqual([empty.ok, empty.hard], [false, false]);
  const noSession = await checkSupervisorModel({ createSession: async () => { throw new Error("Model is not available"); } }, { cwd: "x", system: "s" });
  assert.equal(noSession.hard, true);
  assert.equal(closed.n, 3);
});

test("an error event during the reply counts even when the call resolves", async () => {
  const verdict = await checkSupervisorModel({
    async createSession(spec) {
      return { async sendAndWait() { spec.onEvent({ type: "error", message: "Model is not available" }); return { text: "x" }; }, async close() {} };
    }
  }, { cwd: "x", system: "s" });
  assert.equal(verdict.code, "model-unavailable");
});

test("fake engine answers the model check by default and can be scripted to fail", async () => {
  const dir = mkdtempSync(join(tmpdir(), "mc-"));
  try {
    assert.equal((await createFake({ root: dir, data: dir, script: {} }).verifyModel()).ok, true);
    const failing = await createFake({ root: dir, data: dir, script: { modelCheck: { ok: false, code: "model-unavailable", hard: true, message: "no" } } }).verifyModel();
    assert.deepEqual([failing.ok, failing.hard], [false, true]);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("launch proof passes only when the model answered for this version, and fails on a recorded model failure", () => {
  const dir = mkdtempSync(join(tmpdir(), "lp-"));
  const updates = join(dir, "data", "updates");
  try {
    mkdirSync(updates, { recursive: true });
    assert.equal(readProof(dir, "1.2.3").state, "waiting");
    writeFileSync(join(updates, "healthy.json"), JSON.stringify({ version: "1.2.3" }));
    assert.equal(readProof(dir, "1.2.3").state, "waiting", "healthy without a model answer is not a pass");
    writeFileSync(join(updates, "model-verified.json"), JSON.stringify({ version: "1.2.2" }));
    assert.equal(readProof(dir, "1.2.3").state, "waiting", "an answer for another version is not a pass");
    writeFileSync(join(updates, "model-verified.json"), JSON.stringify({ version: "1.2.3" }));
    assert.equal(readProof(dir, "1.2.3").state, "passed");
    writeFileSync(join(updates, "health-failure.json"), JSON.stringify({ version: "1.2.3", code: "model-unavailable", message: "x" }));
    assert.equal(readProof(dir, "1.2.3").state, "failed");
    rmSync(join(updates, "health-failure.json"));
    writeFileSync(join(dir, "data", "app-status.json"), JSON.stringify({ copilotAuth: { signedIn: false, status: "no-account" } }));
    assert.match(readProof(dir, "1.2.3").reason, /sign-in failed/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("proof root uses unused shortcuts, never the live ones, copies only the pin file and uses the real engine", () => {
  const dir = mkdtempSync(join(tmpdir(), "lp-"));
  try {
    const live = join(dir, "live");
    const temp = join(dir, "temp");
    mkdirSync(live, { recursive: true });
    mkdirSync(join(temp, "engine", "copilot"), { recursive: true });
    writeFileSync(join(live, "copilot-auth.json"), '{"pinnedLogin":"octo_corp"}');
    writeFileSync(join(live, "conversation.json"), "private");
    writeFileSync(join(temp, "engine", "copilot", "edition.json"), JSON.stringify({ singleInstance: { mutex: "a", pipePrefix: "b" }, startupRegistryValue: "c" }));
    prepareProofRoot(temp, live);
    assert.match(readFileSync(join(temp, "data", "settings.json"), "utf8"), /F23/);
    assert.match(readFileSync(join(temp, "data", "voice-settings.json"), "utf8"), /F24/);
    assert.equal(readFileSync(join(temp, "data", "copilot-auth.json"), "utf8"), '{"pinnedLogin":"octo_corp"}');
    assert.throws(() => readFileSync(join(temp, "data", "conversation.json")));
    const source = readFileSync(new URL("../runtime/launch-proof.mjs", import.meta.url), "utf8");
    assert.match(source, /delete env\.MYDOT_ENGINE/);
    assert.match(source, /windowsHide: true/);
    const release = readFileSync(new URL("../runtime/release.mjs", import.meta.url), "utf8");
    assert.match(release, /await prove\(root, stage, version/, "staging must run the real-engine launch proof");
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
