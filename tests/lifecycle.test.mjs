// Tests worker lifecycle: settings, warm/live caps, idle expiry, turn tracking, lifecycle tools, and park/resume/restart behavior on the fake engine.
import test from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, copyFileSync, cpSync, readdirSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { lifecycleSettings, planWarm, planRoom, expiredWarm, TurnTracker, runningCount, poolStats, createKindRegistry } from "../runtime/lifecycle.mjs";
import { normalizeTopic, Ledger, COORDINATOR_TOOLS, taskListing } from "../runtime/core.mjs";
import { loadWorkerSettings, saveWorkerSettings } from "../runtime/files.mjs";

const runtimeDir = fileURLToPath(new URL("../runtime/", import.meta.url));
const engineDir = fileURLToPath(new URL("../engine/", import.meta.url));
const hostSource = readFileSync(join(runtimeDir, "host.mjs"), "utf8");

const pool = entries => new Map(entries.map(([id, warm, used]) => [id, { warm, lastUsedAt: used }]));

test("settings are clamped and defaulted", () => {
  assert.deepEqual(lifecycleSettings(), { warmIdleMinutes: 20, maxWarm: 3, maxLive: 6 });
  assert.deepEqual(lifecycleSettings({ warmIdleMinutes: 0, maxWarm: 99, maxLive: 2 }), { warmIdleMinutes: 1, maxWarm: 6, maxLive: 6 });
  assert.equal(lifecycleSettings({ warmIdleMinutes: "x" }).warmIdleMinutes, 20);
});

test("worker settings file keeps lifecycle limits across saves", () => {
  const data = mkdtempSync(join(tmpdir(), "mydot-life-"));
  try {
    assert.equal(loadWorkerSettings(data).maxWarm, 3);
    writeFileSync(join(data, "worker-settings.json"), JSON.stringify({ allowAll: true, maxWarm: 2, warmIdleMinutes: 5 }));
    saveWorkerSettings(data, { allowAll: false });
    const saved = loadWorkerSettings(data);
    assert.deepEqual([saved.allowAll, saved.maxWarm, saved.warmIdleMinutes, saved.maxLive], [false, 2, 5, 6]);
  } finally { rmSync(data, { recursive: true, force: true }); }
});

test("warm cap parks least recently used first", () => {
  const active = pool([["a", true, 10], ["b", true, 5], ["c", true, 20], ["self", false, 30]]);
  const plan = planWarm(active, "self", { warmIdleMinutes: 20, maxWarm: 3, maxLive: 6 });
  assert.deepEqual(plan.park, ["b"]);
  assert.equal(plan.ok, true);
});

test("live cap counts running sessions and parks warm ones to fit", () => {
  const limits = { warmIdleMinutes: 20, maxWarm: 3, maxLive: 6 };
  const active = pool([["r1", false, 1], ["r2", false, 1], ["r3", false, 1], ["w1", true, 9], ["w2", true, 3], ["self", false, 1]]);
  assert.equal(active.size, 6);
  const plan = planWarm(active, "self", limits);
  assert.equal(plan.ok, true);
  assert.deepEqual(plan.park, []);
  const crowded = pool([["r1", false, 1], ["r2", false, 1], ["r3", false, 1], ["r4", false, 1], ["w1", true, 9], ["w2", true, 3], ["self", false, 1]]);
  const parked = planWarm(crowded, "self", limits);
  assert.deepEqual(parked.park, ["w2"]);
  const room = planRoom(pool([["r1", false, 1], ["r2", false, 1], ["r3", false, 1], ["w1", true, 9], ["w2", true, 3], ["w3", true, 5]]), limits);
  assert.deepEqual(room.park, ["w2"]);
  assert.equal(room.ok, true);
  assert.equal(planRoom(pool(Array.from({ length: 6 }, (_, i) => [`r${i}`, false, 1])), limits).ok, false);
  assert.equal(planWarm(pool([["self", false, 1]]), "self", { ...limits, maxWarm: 0 }).ok, false);
});

test("idle timer expires warm workers only after their limit", () => {
  const settings = { warmIdleMinutes: 20, maxWarm: 3, maxLive: 6 };
  const now = 100 * 60000;
  const active = pool([["old", true, now - 21 * 60000], ["fresh", true, now - 5 * 60000], ["busy", false, 0], ["custom", true, now - 6 * 60000]]);
  assert.deepEqual(expiredWarm(active, now, settings, id => id === "custom" ? 5 : undefined).sort(), ["custom", "old"]);
  assert.deepEqual(poolStats(active), { live: 4, warm: 3, running: 1 });
  assert.equal(runningCount(active), 1);
});

test("one tracker completes every turn of a long-lived fake session", () => {
  const tracker = new TurnTracker();
  const ev = (type, fields = {}) => ({ type, ...fields });
  assert.equal(tracker.observe(ev("idle")), null, "idle before a turn is ignored");
  tracker.begin();
  assert.equal(tracker.observe(ev("idle")), null, "stale idle before the request started is ignored");
  tracker.observe(ev("user"));
  tracker.observe(ev("assistant", { text: "sub-agent", agentId: "x" }));
  tracker.observe(ev("assistant", { text: "first" }));
  assert.deepEqual(tracker.observe(ev("idle")), { kind: "done", text: "first" });
  assert.equal(tracker.observe(ev("idle")), null, "closed turn ignores further idles");
  tracker.begin();
  tracker.observe(ev("user"));
  tracker.observe(ev("assistant", { text: "second" }));
  assert.equal(tracker.observe(ev("idle", { mode: "autopilot" })), null);
  assert.deepEqual(tracker.observe(ev("idle")), { kind: "done", text: "second" });
  tracker.begin();
  tracker.observe(ev("user"));
  assert.equal(tracker.observe(ev("idle", { aborted: true })).kind, "error");
  tracker.begin();
  assert.deepEqual(tracker.observe(ev("error", { message: "boom" })), { kind: "error", message: "boom" });
});

test("topics are slugs and ledgers drop warm state on restart", () => {
  assert.equal(normalizeTopic(undefined), "");
  assert.equal(normalizeTopic("  Memory Fixes "), "memory-fixes");
  assert.throws(() => normalizeTopic("../etc"), /not a slug/);
  assert.throws(() => normalizeTopic("x".repeat(50)), /not a slug/);
  const data = mkdtempSync(join(tmpdir(), "mydot-ledger-"));
  try {
    const first = new Ledger(data);
    const task = first.create("Task", "copilot-cli", [], { title: "Voice follow-ups", topic: "voice" });
    first.update(task.id, { state: "idle-warm", keepAlive: true });
    const next = new Ledger(data);
    const loaded = next.get(task.id);
    assert.equal(loaded.state, "result-ready");
    assert.equal(loaded.keepAlive, false);
    assert.equal(loaded.topic, "voice");
    assert.equal(next.recoverable().length, 0, "a warm session must not be auto-resumed after restart");
    const listing = taskListing(next.tasks, () => ({}), {});
    assert.equal(listing.tasks[0].topic, "voice");
  } finally { rmSync(data, { recursive: true, force: true }); }
});

test("tool layer lists the three lifecycle tools and routes through the worker-kind seam", () => {
  for (const name of ["resume_worker", "keep_alive", "close_topic"]) {
    assert.ok(COORDINATOR_TOOLS.includes(name));
    assert.match(hostSource, new RegExp(`tool\\("${name}"`));
  }
  assert.equal(COORDINATOR_TOOLS.length, 22);
  assert.match(hostSource, /const workerKinds = \{/);
  assert.match(hostSource, /kindFor\(task\)\.deliver\(/);
  assert.match(hostSource, /kindFor\(task\)\.start\(/);
  assert.equal(createKindRegistry({ a: 1, b: 2 }, "a")({ harness: "b" }), 2);
  assert.equal(createKindRegistry({ a: 1 }, "a")({ harness: "zzz" }), 1);
});

test("UI button and supervisor tool share one resume function; no SDK server-wide idle timer", () => {
  assert.match(hostSource, /case "resume":\s*await resumeWorker\(command\.id/);
  assert.match(hostSource, /resumeWorkerTool[\s\S]*await resumeWorker\(/);
  assert.doesNotMatch(hostSource, /sessionIdleTimeoutSeconds/);
  assert.doesNotMatch(hostSource, /session\.sendAndWait\(\{\s*attachments/);
});

// ---- host integration with a fake SDK (no Copilot, no network, no audio) ----

const FAKE_SDK = `
import { randomUUID } from "node:crypto";
import { appendFileSync } from "node:fs";
const log = entry => appendFileSync(process.env.FAKE_SDK_LOG, JSON.stringify(entry) + "\\n");
export const createAttributedResult = result => result;
class FakeSession {
  constructor(config, id, kind) {
    this.config = config; this.sessionId = id ?? randomUUID(); this.kind = kind; this.turns = 0; this.disconnected = false;
    this.supervisor = (config.tools ?? []).some(t => t.name === "dispatch_worker");
    this.rpc = { tools: {
      initializeAndValidate: async () => {},
      getCurrentMetadata: async () => ({ tools: (config.tools ?? []).map(t => ({ name: t.name })) })
    } };
    log({ op: kind, session: this.sessionId, supervisor: this.supervisor });
  }
  emit(type, data) { this.config.onEvent?.({ id: randomUUID(), timestamp: new Date().toISOString(), type, data }); }
  async send(options) {
    if (this.disconnected) throw new Error("Session is disconnected");
    const prompt = options.prompt;
    const turn = ++this.turns;
    log({ op: "send", session: this.sessionId, turn, mode: options.mode, prompt: prompt.slice(0, 50) });
    setTimeout(() => {
      this.emit("user.message", { messageId: "m" + turn });
      setTimeout(() => {
        if (this.aborted) return this.emit("session.idle", { aborted: true });
        this.emit("assistant.message", { content: "REPLY" + turn });
        this.emit("session.idle", {});
      }, /SLOW/.test(prompt) ? 600 : 15);
    }, 5);
    return "m" + turn;
  }
  async sendAndWait(options) {
    const prompt = options.prompt;
    let content;
    if (prompt.startsWith("SCRIPT:")) {
      const results = [];
      for (const step of JSON.parse(prompt.slice(7))) {
        const tool = this.config.tools.find(t => t.name === step.tool);
        try { results.push(await tool.handler(step.args ?? {}, { toolCallId: randomUUID() })); }
        catch (error) { results.push({ thrown: error.message }); }
      }
      content = "RESULTS:" + JSON.stringify(results);
    } else content = "NOTE:" + prompt;
    this.emit("assistant.message", { content });
    return { data: { content } };
  }
  async abort() { this.aborted = true; this.emit("session.idle", { aborted: true }); }
  async disconnect() { this.disconnected = true; log({ op: "disconnect", session: this.sessionId }); }
}
export class CopilotClient {
  async start() {}
  async stop() {}
  async getAuthStatus() { return { isAuthenticated: true }; }
  async createSession(config) { return new FakeSession(config, config.sessionId, "create"); }
  async resumeSession(id, config) { return new FakeSession(config, id, "resume"); }
}
`;

const AUTH_STUB = `
export const loadPinnedLogin = () => "tester";
export const migratePinnedLogin = () => ({ migrated: false });
export const resolvePinnedToken = () => ({ ok: true, token: "fake" });
export const sanitizedEnvironment = env => ({ ...env });
export const checkIdentity = () => ({ ok: true });
export const authStatus = () => ({ ok: true });
`;

function startHost(settings, reuseBase) {
  const base = reuseBase ?? mkdtempSync(join(tmpdir(), "mydot-lifecycle-"));
  const runtime = join(base, "runtime");
  const root = join(base, "root");
  if (!reuseBase) {
    mkdirSync(runtime, { recursive: true });
    mkdirSync(join(root, "data"), { recursive: true });
    for (const name of readdirSync(runtimeDir)) if (name.endsWith(".mjs")) copyFileSync(join(runtimeDir, name), join(runtime, name));
    cpSync(engineDir, join(base, "engine"), { recursive: true });
    writeFileSync(join(base, "engine", "copilot", "auth.mjs"), AUTH_STUB);
    const sdk = join(base, "node_modules", "@github", "copilot-sdk");
    mkdirSync(sdk, { recursive: true });
    writeFileSync(join(sdk, "package.json"), JSON.stringify({ name: "@github/copilot-sdk", type: "module", main: "index.mjs", exports: "./index.mjs" }));
    writeFileSync(join(sdk, "index.mjs"), FAKE_SDK);
    writeFileSync(join(root, "data", "worker-settings.json"), JSON.stringify({ allowAll: true, ...settings }));
  }
  const logPath = join(base, "sdk.log");
  writeFileSync(logPath, "");
  const child = spawn(process.execPath, [join(runtime, "host.mjs"), root], {
    cwd: base, windowsHide: true, stdio: ["pipe", "pipe", "pipe"], env: { ...process.env, FAKE_SDK_LOG: logPath }
  });
  const events = [];
  const tasks = new Map();
  let stderr = "";
  child.stderr.on("data", chunk => { stderr += chunk; });
  child.stdin.on("error", () => {});
  createInterface({ input: child.stdout }).on("line", line => {
    const event = JSON.parse(line);
    events.push(event);
    if (event.type === "task") tasks.set(event.task.id, { ...event.task });
    if (event.type === "ready") for (const task of event.tasks) tasks.set(task.id, { ...task });
  });
  const host = {
    base, root, events, tasks,
    sdkLog: () => readFileSync(logPath, "utf8").split("\n").filter(Boolean).map(line => JSON.parse(line)),
    send: command => child.stdin.write(JSON.stringify(command) + "\n"),
    async waitFor(predicate, what, ms = 15000) {
      const start = Date.now();
      while (Date.now() - start < ms) {
        const hit = predicate();
        if (hit) return hit;
        if (child.exitCode !== null) throw new Error(`host exited while waiting for ${what}: ${stderr.slice(-500)} ${JSON.stringify(events.filter(e => e.type === "fatal" || e.type === "error"))}`);
        await new Promise(resolve => setTimeout(resolve, 20));
      }
      throw new Error(`timed out waiting for ${what}; states: ${JSON.stringify([...tasks.values()].map(t => [t.title, t.state]))}; errors: ${JSON.stringify(events.filter(e => e.type === "fatal" || e.type === "error"))}`);
    },
    // Runs supervisor tool calls through the fake supervisor session and returns their results.
    async script(steps) {
      const before = events.filter(e => e.type === "message").length;
      host.send({ type: "submit", text: "SCRIPT:" + JSON.stringify(steps) });
      const message = await host.waitFor(() => events.filter(e => e.type === "message").slice(before).find(e => e.text.startsWith("RESULTS:")), "script results");
      return JSON.parse(message.text.slice(8));
    },
    state: id => tasks.get(id)?.state,
    async until(id, state) { return host.waitFor(() => host.state(id) === state && tasks.get(id), `${id} to be ${state}`); },
    notifications: () => events.filter(e => e.type === "message" && e.text.startsWith("NOTE:[worker update]")),
    async close(keep = false) {
      if (child.exitCode === null) {
        host.send({ type: "shutdown" });
        await new Promise(resolve => { child.once("exit", resolve); setTimeout(() => { child.kill(); resolve(); }, 5000).unref(); });
      }
      if (!keep) rmSync(base, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  };
  return host;
}

const dispatchStep = (title, topic, objective = "Do the work") => ({ tool: "dispatch_worker", args: { objective, title, topic } });

test("fake-session host: park, resume, warm follow-up, close, caps, cancel and shutdown", async () => {
  const host = startHost({ maxWarm: 2, maxLive: 6 });
  try {
    await host.waitFor(() => host.events.some(e => e.type === "ready"), "host ready");
    await host.waitFor(() => host.events.some(e => e.type === "message" && e.text.startsWith("NOTE:[myDot startup]")), "startup turn");

    // A one-shot worker parks after its turn; the topic is stored.
    const [a] = await host.script([dispatchStep("Voice settings research", "Voice")]);
    assert.equal(a.id.length > 10, true);
    await host.until(a.id, "result-ready");
    const parked = host.tasks.get(a.id);
    assert.equal(parked.topic, "voice");
    assert.equal(parked.result, "REPLY1");
    await host.waitFor(() => host.sdkLog().some(e => e.op === "disconnect" && e.session === parked.sessionId), "parked session disconnect");

    // A parked worker cannot be messaged, and the error points at resume_worker.
    const [refused] = await host.script([{ tool: "message_worker", args: { id: a.id, message: "hello again" } }]);
    assert.equal(refused.ok, false);
    assert.match(refused.error.message, /resume_worker/);

    // resume_worker uses the same path as the Resume button (resumeSession, same checks).
    const [bad] = await host.script([{ tool: "resume_worker", args: { id: "no-such-worker", text: "x" } }]);
    assert.equal(bad.ok, false);
    const [resumed] = await host.script([{ tool: "resume_worker", args: { id: a.id, text: "continue on voice" } }]);
    assert.equal(resumed.ok, true);
    await host.waitFor(() => host.sdkLog().some(e => e.op === "resume" && e.session === parked.sessionId), "resumeSession call");
    await host.waitFor(() => host.state(a.id) === "result-ready" && host.sdkLog().filter(e => e.op === "send" && e.session === parked.sessionId).length === 2
      && host.notifications().filter(e => e.text.includes(a.id)).length === 2, "resumed turn finished and reported");
    assert.match(host.sdkLog().filter(e => e.op === "send" && e.session === parked.sessionId)[1].prompt, /myDot recovery/);

    // keep_alive on a running worker keeps the session warm; the follow-up goes through session.send on the same session.
    const [b] = await host.script([dispatchStep("Memory report follow-ups", "memory", "SLOW first pass")]);
    await host.until(b.id, "running");
    const [kept] = await host.script([{ tool: "keep_alive", args: { id: b.id, minutes: 10 } }]);
    assert.equal(kept.ok, true);
    const warm = await host.until(b.id, "idle-warm");
    assert.equal(warm.keepAlive, true);
    assert.equal(host.sdkLog().some(e => e.op === "disconnect" && e.session === warm.sessionId), false, "warm session must stay connected");
    await host.waitFor(() => host.notifications().filter(e => e.text.includes(b.id)).length === 1, "one update for the first turn");
    const [sent] = await host.script([{ tool: "message_worker", args: { id: b.id, message: "second question" } }]);
    assert.equal(sent.ok, true);
    await host.waitFor(() => host.tasks.get(b.id).result === "REPLY2" && host.state(b.id) === "idle-warm", "warm follow-up turn");
    assert.equal(host.sdkLog().filter(e => e.op === "send" && e.session === warm.sessionId).length, 2);
    assert.equal(host.sdkLog().filter(e => e.session === warm.sessionId && (e.op === "create" || e.op === "resume")).length, 1);
    await host.waitFor(() => host.notifications().filter(e => e.text.includes(b.id)).length === 2, "second update");
    assert.equal(host.notifications().filter(e => e.text.includes(b.id)).length, 2, "exactly one update per turn, none for going warm");

    // A resume of a warm worker is refused.
    const [again] = await host.script([{ tool: "resume_worker", args: { id: b.id, text: "x" } }]);
    assert.equal(again.ok, false);
    assert.match(again.error.message, /idle-warm|message_worker/);

    // close_topic parks it now, clears keep-alive, stays resumable.
    const [closed] = await host.script([{ tool: "close_topic", args: { id: b.id } }]);
    assert.equal(closed.ok, true);
    const afterClose = await host.until(b.id, "result-ready");
    assert.equal(afterClose.keepAlive, false);
    await host.waitFor(() => host.sdkLog().some(e => e.op === "disconnect" && e.session === warm.sessionId), "close disconnects");
    const [after] = await host.script([{ tool: "message_worker", args: { id: b.id, message: "still there?" } }]);
    assert.match(after.error.message, /resume_worker/);

    // Cap: with maxWarm 2 the third warm worker parks the least recently used one.
    const ids = [];
    for (const topic of ["one", "two", "three"]) {
      const [w] = await host.script([dispatchStep(`Warm topic ${topic}`, topic, "SLOW warm")]);
      await host.until(w.id, "running");
      await host.script([{ tool: "keep_alive", args: { id: w.id } }]);
      await host.until(w.id, "idle-warm").catch(async () => host.until(w.id, "result-ready"));
      ids.push(w.id);
    }
    await host.waitFor(() => host.state(ids[0]) === "result-ready" && host.state(ids[1]) === "idle-warm" && host.state(ids[2]) === "idle-warm", "LRU warm worker parked");
    assert.equal(host.tasks.get(ids[0]).keepAlive, false);
    const life = host.events.filter(e => e.type === "worker-lifecycle");
    assert.ok(life.some(e => e.event === "park" && e.reason === "cap" && e.id === ids[0]));
    assert.ok(life.some(e => e.event === "park" && e.reason === "closed"));
    assert.ok(life.some(e => e.event === "resume" && e.id === a.id));
    assert.ok(life.some(e => e.event === "warm"));
    assert.ok(life.every(e => Object.keys(e).every(k => ["type", "event", "id", "reason", "live", "warm", "running"].includes(k))), "lifecycle events carry no text");
    assert.ok(life.at(-1).warm <= 2 && life.at(-1).live <= 6);

    // Cancel works on a warm worker.
    await host.send({ type: "cancel", id: ids[2] });
    await host.until(ids[2], "cancelled");
  } finally {
    await host.close().catch(() => {});
  }
});

test("fake-session host: worker interrupted mid-turn by an app restart is auto-resumed with no user action", async () => {
  const first = startHost({ maxWarm: 3 });
  let second;
  try {
    await first.waitFor(() => first.events.some(e => e.type === "ready"), "host ready");
    const [w] = await first.script([dispatchStep("Long job", "longjob", "SLOW first pass")]);
    await first.until(w.id, "running");
    const sessionId = first.tasks.get(w.id).sessionId;
    await first.close(true);
    const saved = JSON.parse(readFileSync(join(first.root, "data", "tasks.json"), "utf8")).find(t => t.id === w.id);
    assert.equal(saved.state, "interrupted");
    assert.equal(saved.autoResume, true);

    second = startHost({}, first.base);
    await second.waitFor(() => second.events.some(e => e.type === "ready"), "relaunched host ready");
    await second.waitFor(() => second.sdkLog().some(e => e.op === "resume" && e.session === sessionId), "auto resumeSession after relaunch");
    await second.waitFor(() => second.state(w.id) === "result-ready", "recovered worker finishes");
    assert.match(second.sdkLog().find(e => e.op === "send" && e.session === sessionId).prompt, /myDot recovery/);
  } finally {
    await second?.close().catch(() => {});
    rmSync(first.base, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
});

test("fake-session host: warm worker survives shutdown as result-ready, never interrupted", async () => {
  const host = startHost({ maxWarm: 3 });
  let tasksPath;
  try {
    await host.waitFor(() => host.events.some(e => e.type === "ready"), "host ready");
    const [w] = await host.script([dispatchStep("Warm at shutdown", "shutdown", "SLOW warm")]);
    await host.until(w.id, "running");
    await host.script([{ tool: "keep_alive", args: { id: w.id } }]);
    await host.until(w.id, "idle-warm");
    const [missing] = await host.script([{ tool: "keep_alive", args: { id: "nothing-here" } }]);
    assert.equal(missing.ok, false);
    tasksPath = join(host.root, "data", "tasks.json");
    host.send({ type: "shutdown" });
    await host.waitFor(() => { try { return JSON.parse(readFileSync(tasksPath, "utf8")).find(t => t.id === w.id)?.state === "result-ready"; } catch { return false; } }, "ledger result-ready after shutdown");
    const saved = JSON.parse(readFileSync(tasksPath, "utf8")).find(t => t.id === w.id);
    assert.equal(saved.keepAlive, false);
  } finally {
    await host.close().catch(() => {});
  }
});
