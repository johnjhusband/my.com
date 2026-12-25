// Live recovery check: runs the real host over three launches to verify supervisor context, visible history and automatic worker recovery.
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { resolve, join } from "node:path";
import { mkdtempSync, mkdirSync, rmSync, readFileSync } from "node:fs";
import assert from "node:assert/strict";

const checks = resolve("data", "checks");
mkdirSync(checks, { recursive: true });
const root = mkdtempSync(join(checks, "recovery-"));
const marker = `MYDOT_CONTEXT_${Date.now()}`;
const hosts = [];
function host() {
  const child = spawn(process.execPath, [resolve("runtime", "host.mjs"), root], {
    cwd: resolve("."), windowsHide: true, stdio: ["pipe", "pipe", "pipe"]
  });
  const events = [];
  let error;
  let stderr = "";
  const pending = new Set();
  const check = () => {
    for (const waiter of pending) {
      const event = events.find(waiter.predicate);
      if (event || error) {
        clearTimeout(waiter.timer); pending.delete(waiter);
        error ? waiter.reject(error) : waiter.resolve(event);
      }
    }
  };
  const send = command => child.stdin.write(JSON.stringify(command) + "\n");
  child.stderr.on("data", chunk => { stderr = (stderr + chunk).slice(-2000); });
  createInterface({ input: child.stdout }).on("line", line => {
    try {
      const event = JSON.parse(line);
      events.push(event);
      if (event.type === "fatal" || event.type === "error") error = new Error(event.text);
      if (event.type === "decision") send({ type: "approve", id: event.id, allow: false });
      check();
    } catch (problem) { error = problem; check(); }
  });
  const exit = new Promise((resolveExit, reject) => child.on("exit", code =>
    code === 0 ? resolveExit() : reject(new Error(`Host exited ${code}: ${stderr}`))));
  const wait = predicate => new Promise((resolveWait, reject) => {
    const waiter = { predicate, resolve: resolveWait, reject };
    waiter.timer = setTimeout(() => { pending.delete(waiter); reject(new Error(`Recovery check timed out: ${stderr}`)); }, 180000);
    pending.add(waiter); check();
  });
  const result = { child, events, send, wait, exit };
  hosts.push(result);
  return result;
}
try {
  const first = host();
  const initial = await first.wait(e => e.type === "ready");
  first.send({ type: "submit", id: "remember", text: `Remember this exact conversation marker: ${marker}. Acknowledge briefly. This is context, not an execution task; do not dispatch a worker.` });
  await first.wait(e => e.type === "message" && e.text.includes(marker));
  await first.wait(e => e.type === "supervisor-state" && !e.busy);
  first.send({ type: "shutdown" });
  await first.exit;

  const second = host();
  const reopened = await second.wait(e => e.type === "ready");
  assert.equal(reopened.sessionId, initial.sessionId);
  assert.ok(second.events.find(e => e.type === "history").entries.some(e => e.text.includes(marker)));
  second.send({ type: "submit", id: "recall", text: "What exact conversation marker did I ask you to remember? Reply with that marker, without tools." });
  await second.wait(e => e.type === "message" && e.text.includes(marker));
  await second.wait(e => e.type === "supervisor-state" && !e.busy);
  second.send({ type: "submit", id: "worker", text: "Dispatch one worker with no connectors or tools. It must compute 17 times 23 mentally and return exactly MYDOT_RECOVERED:391. This is a harmless recovery check; no files or external actions." });
  const running = await second.wait(e => e.type === "task" && e.task.state === "running");
  second.send({ type: "shutdown" });
  await second.exit;
  const saved = JSON.parse(readFileSync(join(root, "data", "tasks.json"), "utf8"));
  assert.equal(saved.length, 1);
  assert.ok(["interrupted", "running", "starting"].includes(saved[0].state), `Worker finished before interruption: ${saved[0].state}`);

  const third = host();
  const recovered = await third.wait(e => e.type === "task" && e.task.state === "result-ready");
  assert.equal(recovered.task.id, running.task.id);
  assert.equal(recovered.task.sessionId, running.task.sessionId);
  assert.match(recovered.task.result, /MYDOT_RECOVERED:\s*391/);
  const records = JSON.parse(readFileSync(join(root, "data", "tasks.json"), "utf8"));
  assert.equal(records.length, 1, "Recovery created a duplicate worker.");
  await third.wait(e => e.type === "message" && /391/.test(e.text));
  third.send({ type: "shutdown" });
  await third.exit;
  console.log("Verified real SDK supervisor/context continuity, visible-history restoration and automatic same-session worker recovery across three host launches.");
} finally {
  for (const active of hosts) {
    if (active.child.exitCode === null) {
      active.send({ type: "shutdown" });
      await active.exit.catch(() => {});
    }
  }
  rmSync(root, { recursive: true });
}
