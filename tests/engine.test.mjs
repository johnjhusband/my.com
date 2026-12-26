// Tests the engine contract, editions, prompt stability, the fake and Copilot engines, and the shared host running on the fake engine.
import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { createHash } from "node:crypto";
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, cpSync, readdirSync, copyFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { supervisorPrompt } from "../runtime/core.mjs";
import { assertEngine, assertSession, assertEvent } from "../engine/contract.mjs";
import { LEGACY_CORTANA, loadEdition, selectedEditionId, listEditions } from "../engine/edition.mjs";
import { createEngine as createFake } from "../engine/fake/index.mjs";
import { createEngine as createCopilot, normalizeEvent, normalizeRequest } from "../engine/copilot/index.mjs";

const repo = fileURLToPath(new URL("../", import.meta.url));

test("Cortana edition values equal the 0.15.7 literals and are the default", () => {
  const file = JSON.parse(readFileSync(join(repo, "engine", "copilot", "edition.json"), "utf8"));
  assert.deepEqual(file, JSON.parse(JSON.stringify(LEGACY_CORTANA)));
  const empty = mkdtempSync(join(tmpdir(), "mydot-edition-"));
  try {
    assert.deepEqual(loadEdition(empty, {}), LEGACY_CORTANA);
    assert.equal(selectedEditionId(empty, {}), "cortana");
    assert.equal(selectedEditionId(empty, { MYDOT_EDITION: "../x" }), "cortana");
    assert.throws(() => loadEdition(empty, { MYDOT_EDITION: "nope" }), /Unknown edition/);
    mkdirSync(join(empty, "data"));
    writeFileSync(join(empty, "data", "edition.txt"), "claude\n");
    assert.equal(selectedEditionId(empty, {}), "claude");
    assert.equal(selectedEditionId(empty, { MYDOT_EDITION: "cortana" }), "cortana");
  } finally { rmSync(empty, { recursive: true, force: true }); }
  assert.ok(listEditions(repo).some(e => e.edition === "cortana"));
});

// Pinned text: the 0.15.7 prompt minus the removed online-voice clause (online voices no longer exist), with the owner's first name replaced by "the user" (length and hash recomputed).
test("the Cortana supervisor prompt matches the pinned text", () => {
  const text = supervisorPrompt("PROJECT-TEXT", "R:\\root", undefined, "H:\\home");
  assert.equal(text.length, 14844);
  assert.equal(createHash("sha256").update(text).digest("hex"), "d93e60400d0919e6c101a4234a1c5709098ed51fbc9818c2a81aa08eb011715d");
});

test("worker notes keep the 0.15.7 provider rules for Copilot", () => {
  const notes = createCopilot({ root: repo, data: join(tmpdir(), "mydot-notes"), env: {}, ClientClass: class { }, ghStatus: () => "" }).workerNotes();
  assert.equal(notes, "Use Microsoft/GitHub products/accounts and the tools already available through them.\nDo not connect directly to OpenAI/Anthropic APIs, configure BYOK endpoints, or introduce vendor API keys.");
});

test("fake engine satisfies the contract and plays scripted turns", async () => {
  const data = mkdtempSync(join(tmpdir(), "mydot-fake-"));
  try {
    const engine = assertEngine(createFake({ root: data, data, script: { rules: [{ match: "ask", permission: { kind: "shell" }, reply: "ran" }, { match: "boom", error: "kaput" }] } }));
    assert.deepEqual((await engine.start()).ok, true);
    const events = [];
    const decisions = [];
    const spec = { cwd: data, system: { mode: "append", text: "" }, tools: [], builtins: "worker", onEvent: e => events.push(assertEvent(e)),
      onPermission: r => { decisions.push(r); return { allow: false, feedback: "no" }; } };
    const session = assertSession(await engine.createSession(spec));
    assert.deepEqual(await session.sendAndWait({ text: "hello" }), { text: "echo: hello" });
    assert.deepEqual(events.map(e => e.type), ["user", "assistant", "idle"]);
    assert.match((await session.sendAndWait({ text: "ask" })).text, /^denied: no/);
    assert.equal(decisions[0].kind, "shell");
    events.length = 0;
    await session.sendAndWait({ text: "boom" });
    assert.equal(events.at(-1).message, "kaput");
    assert.equal(engine.hasSession(session.id), true);
    assert.equal(engine.hasSession("missing"), false);
    assert.ok(engine.transcripts.sessionEvents(data, session.id).length >= 3);
    assert.deepEqual(await session.toolInventory(), []);
    assert.throws(() => engine.checkConnectors(["bogus"]));
  } finally { rmSync(data, { recursive: true, force: true }); }
});

test("copilot adapter locks the supervisor down, normalizes events and permissions", async () => {
  const data = mkdtempSync(join(tmpdir(), "mydot-copilot-adapter-"));
  const captured = [];
  class Client {
    constructor(options) { captured.push({ constructed: options }); }
    async start() {}
    async stop() {}
    async getAuthStatus() { return { isAuthenticated: true, login: "tester" }; }
    async createSession(config) { captured.push(config); return { sessionId: config.sessionId ?? "w1", rpc: { tools: { initializeAndValidate: async () => {}, getCurrentMetadata: async () => ({ tools: config.tools.map(t => ({ name: t.name })) }) } }, disconnect: async () => {} }; }
  }
  try {
    const engine = assertEngine(createCopilot({ root: repo, data, home: data, env: { OPENAI_API_KEY: "x", GH_TOKEN: "y", PATH: process.env.PATH }, ClientClass: Client, ghStatus: () => "" }));
    const options = captured[0].constructed;
    assert.equal(options.useLoggedInUser, true, "no login pinned: no token is passed");
    assert.equal(options.gitHubToken, undefined);
    assert.equal((await engine.start()).code, "no-account", "no pinned account: a plain error, not a silent fallback");
    assert.equal(options.env.OPENAI_API_KEY, undefined);
    assert.equal(options.env.GH_TOKEN, undefined);
    const handler = () => ({});
    const events = [];
    const session = await engine.createSession({ id: "sup", cwd: repo, builtins: "none", discoverConfig: false, system: { mode: "replace", text: "SYS" },
      tools: [{ name: "dispatch_worker", description: "d", parameters: {}, handler }], onEvent: e => events.push(e),
      onPermission: r => r.managed ? { allow: false } : { allow: true } });
    const config = captured.at(-1);
    assert.equal(config.sessionId, "sup");
    assert.deepEqual(config.availableTools, ["custom:dispatch_worker"]);
    assert.deepEqual(config.includedBuiltinAgents, []);
    assert.deepEqual(config.mcpServers, {});
    assert.equal(config.enableConfigDiscovery, false);
    assert.equal(config.tools[0].skipPermission, true);
    assert.equal(config.tools[0].defer, "never");
    assert.deepEqual(config.systemMessage, { mode: "replace", content: "SYS" });
    assert.equal((await config.onPermissionRequest({ kind: "shell" })).kind, "approve-once");
    assert.equal((await config.onPermissionRequest({ kind: "shell", requestSandboxBypass: true })).kind, "reject");
    config.onEvent({ type: "assistant.message", id: "a", data: { content: "hi", agentId: "sub" } });
    config.onEvent({ type: "session.idle", data: { aborted: true } });
    config.onEvent({ type: "something.else", data: {} });
    assert.deepEqual(events.map(e => e.type), ["assistant", "idle"]);
    assert.equal(events[0].agentId, "sub");
    assert.equal(session.id, "sup");
    assert.deepEqual(await session.toolInventory(), ["dispatch_worker"]);
    assert.deepEqual(normalizeEvent({ type: "tool.execution_start", data: { toolCallId: "c", toolName: "t", arguments: { a: 1 } } }), { type: "tool-start", callId: "c", name: "t", args: { a: 1 }, agentId: undefined });
    assert.equal(normalizeRequest({ managedApprovalRequired: true, toolCallId: "z" }).managed, true);
    assert.equal(normalizeRequest({ kind: "read", toolCallId: "z" }).callId, "z");
  } finally { rmSync(data, { recursive: true, force: true }); }
});

test("the shared host runs end to end on the fake engine: dispatch and worker result", async () => {
  const base = mkdtempSync(join(tmpdir(), "mydot-fakehost-"));
  const runtime = join(base, "runtime");
  const root = join(base, "root");
  mkdirSync(runtime, { recursive: true });
  mkdirSync(join(root, "data"), { recursive: true });
  for (const name of readdirSync(join(repo, "runtime"))) if (name.endsWith(".mjs")) copyFileSync(join(repo, "runtime", name), join(runtime, name));
  cpSync(join(repo, "engine"), join(base, "engine"), { recursive: true });
  const script = join(base, "script.json");
  writeFileSync(script, JSON.stringify({ rules: [
    { match: "^go", tools: [{ name: "dispatch_worker", call: { input: { objective: "Count the fixture files carefully", title: "Fixture counting" } } }], reply: "dispatched" }
  ] }));
  writeFileSync(join(root, "data", "worker-settings.json"), JSON.stringify({ allowAll: true }));
  const child = spawn(process.execPath, [join(runtime, "host.mjs"), root], {
    cwd: base, windowsHide: true, stdio: ["pipe", "pipe", "pipe"], env: { ...process.env, MYDOT_ENGINE: "fake", MYDOT_FAKE_SCRIPT: script }
  });
  const events = [];
  createInterface({ input: child.stdout }).on("line", line => events.push(JSON.parse(line)));
  child.stdin.on("error", () => {});
  const wait = async (predicate, what) => {
    for (let i = 0; i < 500; i++) { const hit = predicate(); if (hit) return hit; await new Promise(r => setTimeout(r, 20)); }
    throw new Error(`timed out: ${what}; ${JSON.stringify(events.filter(e => e.type === "error" || e.type === "fatal"))}`);
  };
  try {
    await wait(() => events.find(e => e.type === "ready"), "ready");
    assert.equal(events.find(e => e.type === "auth").ok, true);
    assert.equal(events.find(e => e.type === "ready").harnesses[0].id, "copilot-cli");
    child.stdin.write(JSON.stringify({ type: "submit", text: "go please" }) + "\n");
    const done = await wait(() => events.filter(e => e.type === "task").map(e => e.task).find(t => t.state === "result-ready"), "worker result");
    assert.equal(done.result, "echo: Count the fixture files carefully");
    assert.equal(done.title, "Fixture counting");
    assert.ok(done.sessionId);
    await wait(() => events.some(e => e.type === "message" && /\[worker update\]/.test(e.text) === false && e.text === "dispatched"), "supervisor reply");
  } finally {
    child.stdin.write(JSON.stringify({ type: "shutdown" }) + "\n");
    await new Promise(resolve => { child.once("exit", resolve); setTimeout(() => { child.kill(); resolve(); }, 5000).unref(); });
    rmSync(base, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
});
