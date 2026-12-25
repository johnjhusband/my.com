// Tests the shared runtime core: supervisor prompt and tools, ledger and restart recovery, approvals, file tools, attachments, titles and task listing.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, rmSync, existsSync, mkdirSync, writeFileSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { supervisorPrompt, Ledger, Decisions, coordinatorSpec, COORDINATOR_TOOLS, enqueue, startupPrompt, normalizeTitle, validateTitle, ContractProgress, taskListing, taskDetail } from "../runtime/core.mjs";
import { validateAttachments, describeAttachments, nativeAttachments, isInboxRead, INBOX_LIMITS, sniffImageMime } from "../runtime/inbox.mjs";
import { isProjectSourceRead } from "../runtime/profile.mjs";
import { selectMicrosoftServers } from "../engine/copilot/connectors.mjs";
import { Continuity, finishedTurn } from "../runtime/continuity.mjs";
import { conversations as copilotConversations, sessionEvents as copilotSessionEvents } from "../engine/copilot/transcript.mjs";
import { stageRelease } from "../runtime/release.mjs";
import { readTextFile, listDirectory, loadWorkerSettings, saveWorkerSettings, READ_CHUNK, LIST_LIMIT } from "../runtime/files.mjs";
import { ActivityLog, activityReport, describeArguments } from "../runtime/activity.mjs";

const root = fileURLToPath(new URL("../data/tests/", import.meta.url));
mkdirSync(root, { recursive: true });
const transcripts = { conversations: copilotConversations, sessionEvents: copilotSessionEvents };
// Prompt tests read the assembled system text; this adapts the neutral spec to the shape those assertions use.
const coordinatorConfig = (tools, project, allowAll, appRoot) => {
  const spec = coordinatorSpec(tools, project, allowAll, appRoot);
  return { ...spec, systemMessage: { content: spec.system.text } };
};

test("supervisor prompt names Cortana and keeps myDot", () => {
  const p = supervisorPrompt("", root);
  assert.match(p, /Cortana/);
  assert.match(p, /answer to both/);
  assert.match(p, /STANDING RULE - NEVER TELL THE USER WHAT TO DO/);
  assert.match(p, /never end a reply with an offer or a request for him to act/);
  assert.match(p, /no apology, no praise, never say "you are right"/);
  assert.match(p, /myDot/);
  assert.match(p, /ONE QUESTION AT A TIME/);
  assert.match(p, /exactly ONE short question per reply/);
  assert.match(p, /COMPLETE WHEN READ ALOUD/);
  assert.match(p, /REUSE BEFORE SPAWNING/);
  assert.match(p, /send the follow-up with message_worker instead of starting a new worker/);
  assert.match(p, /genuinely separate topic or an independent task that must run in parallel/);
  assert.match(p, /reuse by topic/);
  assert.match(p, /wake it with resume_worker\(id, text\)/);
  assert.match(p, /STANDING RULE - WARM TOPIC WORKERS/);
  assert.match(p, /call keep_alive\(id\)/);
  assert.match(p, /call close_topic\(id\) to park it at once/);
  assert.match(p, /idle-warm/);
  assert.match(p, /Never put substance only in a list or table/);
});

test("supervisor spec carries only the fixed coordinator tools and never approves execution", () => {
  const tools = COORDINATOR_TOOLS.map(name => ({ name }));
  const spec = coordinatorSpec(tools);
  assert.equal(spec.builtins, "none");
  assert.equal(spec.discoverConfig, false);
  assert.equal(spec.system.mode, "replace");
  assert.equal(spec.onPermission({}).allow, false);
  assert.equal(coordinatorSpec(tools, "", () => true).onPermission({ kind: "shell" }).allow, true);
  assert.equal(coordinatorSpec(tools, "", () => true).onPermission({ managed: true }).allow, false);
  assert.equal(coordinatorSpec(tools, "", () => false).onPermission({}).allow, false);
  assert.throws(() => coordinatorSpec([...tools, { name: "powershell" }]));
  assert.throws(() => coordinatorSpec(tools.slice(1)));
});

test("restart queues unfinished sessions, preserves results/cancellations and deduplicates dispatch", () => {
  const directory = mkdtempSync(join(root, "ledger-"));
  try {
    const first = new Ledger(directory);
    const running = first.create("Task A", "copilot-cli", [], { dispatchKey: "request:tool", autoResume: true });
    const done = first.create("Task B");
    const cancelled = first.create("Task C");
    const failed = first.create("Task D");
    const cancelling = first.create("Task E");
    assert.ok(existsSync(running.workspace));
    assert.notEqual(running.workspace, done.workspace);
    first.update(running.id, { state: "running", sessionId: "saved-session" });
    first.update(done.id, { state: "result-ready", result: "Evidence" });
    first.update(cancelled.id, { state: "cancelled", autoResume: false });
    first.update(failed.id, { state: "failed" });
    first.update(cancelling.id, { state: "cancelling" });
    const next = new Ledger(directory);
    assert.equal(next.get(running.id).state, "resume-queued");
    assert.equal(next.get(running.id).sessionId, "saved-session");
    assert.equal(next.get(done.id).state, "result-ready");
    assert.equal(next.get(done.id).result, "Evidence");
    assert.equal(next.get(cancelled.id).state, "cancelled");
    assert.equal(next.get(cancelling.id).state, "cancelled");
    assert.deepEqual(next.recoverable().map(t => t.id), [running.id]);
    assert.equal(next.create("Task A", "copilot-cli", [], { dispatchKey: "request:tool" }).id, running.id);
    assert.equal(next.tasks.length, 5);
    assert.throws(() => next.create("Task", "copilot-cowork"), /no managed/);
    assert.throws(() => next.create(" "), /nonempty/);
  } finally { rmSync(directory, { recursive: true }); }
});

test("continuity persists accepted requests before dispatch and idempotently recovers running turns", () => {
  const directory = mkdtempSync(join(root, "continuity-"));
  try {
    const first = new Continuity(directory, directory);
    const accepted = first.accept("Preserve this intent", "client-request", "user");
    first.update(accepted, { state: "running", messageId: "native-event" });
    first.state.supervisorId = "saved-supervisor";
    first.save();
    const next = new Continuity(directory, directory);
    assert.equal(next.state.supervisorId, "saved-supervisor");
    assert.equal(next.pending()[0].text, "Preserve this intent");
    assert.equal(next.accept("Duplicate transport", "client-request", "user").text, "Preserve this intent");
    assert.equal(next.state.requests.length, 1);
    next.update(next.pending()[0], { state: "done" });
    assert.equal(new Continuity(directory, directory).pending().length, 0);
    assert.equal(existsSync(next.path + ".tmp"), false);
    writeFileSync(next.path, "{invalid");
    assert.throws(() => new Continuity(directory, directory));
    assert.equal(readFileSync(next.path, "utf8"), "{invalid");
  } finally { rmSync(directory, { recursive: true }); }
});

test("legacy migration identifies only supervisor sessions and restores exact visible conversation", () => {
  const directory = mkdtempSync(join(root, "migration-"));
  try {
    const events = [
      { id: "s", type: "session.start", timestamp: "2026-12-14T20:00:00Z", data: { context: { cwd: directory } } },
      { id: "u", type: "user.message", timestamp: "2026-12-14T20:00:01Z", data: { content: "Remember the exact words." } },
      { id: "a", type: "assistant.message", timestamp: "2026-12-14T20:00:02Z", data: { content: "Original reply." } },
      { id: "n", type: "user.message", timestamp: "2026-12-14T20:00:03Z", data: { content: "[worker update]\ninternal evidence" } }
    ];
    for (const [id, cwd] of [["supervisor-id", directory], ["worker-id", join(directory, "workspace")]]) {
      const path = join(directory, "copilot", "session-state", id);
      mkdirSync(path, { recursive: true });
      writeFileSync(join(path, "events.jsonl"), events.map((e, i) =>
        JSON.stringify(i === 0 ? { ...e, data: { context: { cwd } } } : e)).join("\n") + "\n{partial");
    }
    const state = new Continuity(directory, directory, transcripts);
    assert.equal(state.state.supervisorId, "supervisor-id");
    assert.deepEqual(state.history(directory, directory).map(e => [e.who, e.text]), [
      ["You", "Remember the exact words."], ["myDot", "Original reply."]
    ]);
  } finally { rmSync(directory, { recursive: true }); }
});

test("recovery recognizes a durably completed turn but not an unfinished later user request", () => {
  const completed = [
    { type: "user", text: "task" },
    { type: "assistant", text: "Done with evidence." },
    { type: "idle" }
  ];
  assert.equal(finishedTurn(completed), "Done with evidence.");
  assert.equal(finishedTurn([...completed, { type: "user", text: "Follow-up" }]), null);
});

test("workers can read known myDot source without approving writes, data, policy overrides or bypass requests", () => {
  const directory = mkdtempSync(join(root, "source-"));
  try {
    const source = join(directory, "SOURCE-PROMPT.md");
    const privateData = join(directory, "tasks.json");
    writeFileSync(source, "# Fixture project history");
    writeFileSync(privateData, "{}");
    assert.equal(isProjectSourceRead({ kind: "read", path: source }, directory), true);
    for (const request of [
      { kind: "write", path: source }, { kind: "read", path: privateData },
      { kind: "read", path: source, managed: true },
      { kind: "read", path: source, managed: true },
      { kind: "read", path: directory }, { kind: "read", path: "../SOURCE-PROMPT.md" }
    ]) assert.equal(isProjectSourceRead(request, directory), false);
  } finally { rmSync(directory, { recursive: true }); }
});

test("a cancelled software-update request cannot start a build or create a pending release", async () => {
  const directory = mkdtempSync(join(root, "cancel-update-"));
  try {
    await assert.rejects(stageRelease(directory, () => {}, {
      signal: AbortSignal.abort(new Error("Update cancelled."))
    }), /Update cancelled/);
    assert.equal(existsSync(join(directory, "data", "updates")), false);
  } finally { rmSync(directory, { recursive: true }); }
});

test("approvals are single-use, task-scoped, expire closed, and cancellation unblocks requests", async () => {
  const events = [];
  const decisions = new Decisions(e => events.push(e), 20);
  const accepted = decisions.request("a", "permission", {});
  const id = events.at(-1).id;
  decisions.answer(id, true);
  assert.equal(await accepted, true);
  assert.throws(() => decisions.answer(id, true), /expired/);
  const pending = decisions.request("a", "permission", {});
  const other = decisions.request("b", "permission", {});
  decisions.cancelTask("a");
  assert.equal(await pending, null);
  assert.equal(decisions.pending.size, 1);
  assert.equal(await other, null);
  assert.equal(decisions.pending.size, 0);
});

test("supervisor queue serializes turns and recovers after failure", async () => {
  const order = [];
  const errors = [];
  let queue = Promise.resolve();
  queue = enqueue(queue, async () => { order.push(1); throw new Error("Expected"); }, e => errors.push(e.message));
  queue = enqueue(queue, async () => { order.push(2); }, e => errors.push(e.message));
  await queue;
  assert.deepEqual(order, [1, 2]);
  assert.deepEqual(errors, ["Expected"]);
});

test("workers reuse only registered Microsoft connector metadata, never arbitrary servers or bearer secrets", () => {
  const servers = selectMicrosoftServers({ mcpServers: {
    "microsoft-learn": { type: "http", url: "https://learn.microsoft.com/api/mcp", headers: { Authorization: "not-forwarded" } },
    "fabric-iq": { type: "http", url: "https://api.fabric.microsoft.com/mcp", headers: { "X-Variants": "report", Authorization: "not-forwarded" } },
    "workiq": { type: "http", url: "https://workiq.svc.cloud.microsoft/mcp", oauthPublicClient: true },
    "mrc-mcp": { type: "http", url: "https://api.openai.com/mcp" },
    "powerbi-remote": { type: "http", url: "https://microsoft.com.evil.example/mcp" },
    "OneAsk-CRM": { type: "http", url: "https://oneask.crm.dynamics.com/mcp", disabled: true },
    "arbitrary": { type: "http", url: "https://microsoft.com/mcp" }
  } });
  assert.deepEqual(Object.keys(servers).toSorted(), ["fabric-iq", "microsoft-learn", "workiq"]);
  assert.equal(servers["microsoft-learn"].headers, undefined);
  assert.deepEqual(servers["fabric-iq"].headers, { "X-Variants": "report" });
  assert.equal(servers.workiq.oauthPublicClient, true);
});

test("supervisor file tools are read-only, scoped to home, capped and block secret locations", () => {
  const home = join(root, "home");
  rmSync(home, { recursive: true, force: true });
  mkdirSync(join(home, ".ssh"), { recursive: true });
  mkdirSync(join(home, "myDot", "data", "copilot"), { recursive: true });
  mkdirSync(join(home, "many"), { recursive: true });
  writeFileSync(join(home, "note.txt"), "hello");
  writeFileSync(join(home, "big.txt"), "x".repeat(READ_CHUNK + 10));
  writeFileSync(join(home, "bin.dat"), Buffer.from([1, 0, 2]));
  writeFileSync(join(home, ".ssh", "id_rsa"), "secret");
  writeFileSync(join(home, "myDot", "data", "copilot", "token.json"), "secret");
  mkdirSync(join(home, "myDot", "data", "workspaces"), { recursive: true });
  writeFileSync(join(home, "myDot", "data", "conversation.json"), "private");
  writeFileSync(join(home, "myDot", "data", "workspaces", "ok.txt"), "fine");
  mkdirSync(join(home, ".claude"), { recursive: true });
  writeFileSync(join(home, ".claude", "notes.md"), "private");
  for (let i = 0; i < LIST_LIMIT + 5; i++) writeFileSync(join(home, "many", `f${i}.txt`), "");
  const appRoot = join(home, "myDot");
  assert.equal(readTextFile("note.txt", home, appRoot).content, "hello");
  const big = readTextFile(join(home, "big.txt"), home, appRoot);
  assert.equal(big.truncated, true);
  assert.equal(big.nextOffset, READ_CHUNK);
  assert.equal(readTextFile("bin.dat", home, appRoot).error.code, "binary");
  assert.equal(readTextFile("missing.txt", home, appRoot).error.code, "not-found");
  assert.equal(readTextFile(".ssh\\id_rsa", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile("myDot\\data\\copilot\\token.json", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile("myDot\\data\\conversation.json", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile(".claude\\notes.md", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile("myDot\\data\\workspaces\\ok.txt", home, appRoot).content, "fine");
  assert.equal(readTextFile("..\\outside.txt", home, appRoot).error.code, "out-of-scope");
  assert.equal(readTextFile(root, home, appRoot).error.code, "out-of-scope");
  assert.equal(listDirectory(".ssh", home, appRoot).error.code, "blocked");
  const many = listDirectory("many", home, appRoot);
  assert.equal(many.entries.length, LIST_LIMIT);
  assert.equal(many.truncated, true);
  assert.equal(listDirectory("note.txt", home, appRoot).error.code, "not-a-directory");
  assert.ok(!listDirectory(".", home, appRoot).entries.some(e => e.name === ".ssh"));
});

test("worker allow-all defaults on and persists an explicit opt-out", () => {
  const data = join(root, "settings");
  rmSync(data, { recursive: true, force: true });
  mkdirSync(data, { recursive: true });
  assert.equal(loadWorkerSettings(data).allowAll, true);
  assert.equal(loadWorkerSettings(data).stallSeconds, 300);
  saveWorkerSettings(data, { allowAll: false, stallSeconds: 120 });
  assert.equal(loadWorkerSettings(data).allowAll, false);
  saveWorkerSettings(data, { allowAll: true });
  assert.equal(loadWorkerSettings(data).allowAll, true);
  assert.equal(loadWorkerSettings(data).stallSeconds, 120);
});

test("worker activity log persists redacted entries, reports recency and flags stalled active workers", () => {
  const workspace = join(root, "activity");
  rmSync(workspace, { recursive: true, force: true });
  mkdirSync(workspace, { recursive: true });
  const task = { id: "t1", workspace, state: "running", created: new Date().toISOString() };
  const log = new ActivityLog();
  log.record(task, "command", `powershell curl -H "Authorization: Bearer abcdefghijklmnop1234" password=hunter2secret ghp_${"a".repeat(30)}`);
  log.record(task, "file-write", "edit src.js");
  const raw = readFileSync(join(workspace, "activity.jsonl"), "utf8");
  assert.equal(raw.trim().split("\n").length, 2);
  assert.ok(!/abcdefghijklmnop1234|hunter2secret|ghp_a/.test(raw));
  assert.equal(log.recent(task, 1).length, 1);
  assert.equal(log.recent(task, 1)[0].kind, "file-write");
  const entries = log.recent(task, 20);
  const later = Date.parse(entries.at(-1).t) + 600000;
  assert.equal(activityReport(task, entries, later, 300).possiblyStalled, true);
  assert.equal(activityReport(task, entries, later - 590000, 300).possiblyStalled, false);
  assert.equal(activityReport({ ...task, state: "result-ready" }, entries, later, 300).possiblyStalled, false);
  assert.equal(activityReport({ ...task, state: "awaiting-approval" }, entries, later, 300).waitingForApproval, true);
  assert.equal(describeArguments({ command: "ls", secret: "x" }), "command=ls");
});

test("supervisor prompt tells it to check activity and cancel stalled workers", () => {
  const config = coordinatorConfig(COORDINATOR_TOOLS.map(name => ({ name })));
  assert.match(config.systemMessage.content, /possiblyStalled/);
  assert.match(config.systemMessage.content, /cancel_worker/);
  assert.match(config.systemMessage.content, /message_worker/);
  assert.doesNotMatch(config.systemMessage.content, /cannot be messaged|can't be messaged/i);
});

test("supervisor may read instruction folders under .copilot and .scout but not credentials", () => {
  const home = join(root, "home2");
  rmSync(home, { recursive: true, force: true });
  const appRoot = join(home, "myDot");
  mkdirSync(join(home, ".copilot", "instructions"), { recursive: true });
  mkdirSync(join(home, ".copilot", "session-state"), { recursive: true });
  mkdirSync(join(home, ".scout", "copilot", "instructions"), { recursive: true });
  mkdirSync(join(appRoot, "data", "copilot"), { recursive: true });
  writeFileSync(join(home, ".copilot", "instructions", "wiki-first.instructions.md"), "# contract");
  writeFileSync(join(home, ".copilot", "instructions", "github-token.md"), "secret");
  writeFileSync(join(home, ".copilot", "instructions", "blob.json"), "{}");
  writeFileSync(join(home, ".copilot", "config.json"), "{}");
  writeFileSync(join(home, ".copilot", "session-state", "a.md"), "x");
  writeFileSync(join(home, ".scout", "copilot", "instructions", "scout.md"), "scout");
  writeFileSync(join(appRoot, "data", "copilot", "config.json"), "{}");
  assert.equal(readTextFile(".copilot\\instructions\\wiki-first.instructions.md", home, appRoot).content, "# contract");
  assert.equal(readTextFile(".scout\\copilot\\instructions\\scout.md", home, appRoot).content, "scout");
  assert.equal(listDirectory(".copilot\\instructions", home, appRoot).entries.some(e => e.name === "wiki-first.instructions.md"), true);
  assert.equal(readTextFile(".copilot\\instructions\\github-token.md", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile(".copilot\\instructions\\blob.json", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile(".copilot\\config.json", home, appRoot).error.code, "blocked");
  assert.equal(listDirectory(".copilot\\session-state", home, appRoot).error.code, "blocked");
  assert.equal(readTextFile("myDot\\data\\copilot\\config.json", home, appRoot).error.code, "blocked");
  assert.deepEqual(listDirectory(".copilot", home, appRoot).entries.map(e => e.name), ["instructions"]);
});

test("startup contract prompt requires the supervisor's own read_file without overriding role limits", () => {
  const path = join("C:\\Users\\x", ".copilot", "instructions", "wiki-first.instructions.md");
  const prompt = startupPrompt(path);
  assert.match(prompt, /FIRST action/);
  assert.match(prompt, /read_file/);
  assert.match(prompt, /never permits you to execute/);
  assert.match(startupPrompt(path, "ENOENT"), /ENOENT[\s\S]*blocker/);
  const system = coordinatorConfig(COORDINATOR_TOOLS.map(name => ({ name }))).systemMessage.content;
  assert.match(system, /STARTUP CONTRACT/);
  assert.match(system, /wiki-first\.instructions\.md/);
});

test("worker titles are validated, never derived from the objective, renameable and used to resolve workers", () => {
  assert.equal(normalizeTitle('  "Summarize\nContoso renewal risks." '), "Summarize Contoso renewal risks");
  assert.equal(normalizeTitle(42), "");
  const objective = "Audit the quota tracker for stale rows and report back.";
  assert.equal(validateTitle("Release 0.4.0: allow-all and file tools", objective), "Release 0.4.0: allow-all and file tools");
  for (const bad of [undefined, "", "Title", "Worker", "task", "Read the source prompt", "User wants a thing", "C:\\Users\\example\\myDot\\x.md",
    "Audit the quota tracker for stale", "x".repeat(46)])
    assert.throws(() => validateTitle(bad, objective), /title|Title|placeholder|path|objective|characters/i, String(bad));
  const directory = join(root, "titles");
  rmSync(directory, { recursive: true, force: true });
  const ledger = new Ledger(directory);
  const a = ledger.create(objective, "copilot-cli", [], { title: "Quota audit" });
  const b = ledger.create("Do something else entirely", "copilot-cli", []);
  assert.equal(a.title, "Quota audit");
  assert.equal(b.title, "");
  assert.equal(ledger.resolve("quota audit").id, a.id);
  assert.equal(ledger.resolve(b.id.slice(0, 8)).id, b.id);
  ledger.update(a.id, { state: "result-ready" });
  assert.equal(ledger.rename(a.id.slice(0, 8), "Stale quota rows check").title, "Stale quota rows check");
  assert.throws(() => ledger.rename(b.id, "Title"), /placeholder/);
  assert.equal(new Ledger(directory).get(a.id).title, "Stale quota rows check");
  assert.match(coordinatorConfig(COORDINATOR_TOOLS.map(name => ({ name }))).systemMessage.content, /set_worker_title/);
});

test("supervisor prompt describes the voice tools and keeps workers silent", () => {
  const content = coordinatorConfig(COORDINATOR_TOOLS.map(name => ({ name }))).systemMessage.content;
  for (const tool of ["list_voices", "set_voice", "speak_sample"]) assert.match(content, new RegExp(tool));
  assert.match(content, /workers never produce audio/);
});

test("pasted attachments must be real inbox files within limits and are described honestly", () => {
  const appRoot = join(root, "inboxroot");
  rmSync(appRoot, { recursive: true, force: true });
  const dir = join(appRoot, "data", "inbox", "20260101-000000-000");
  mkdirSync(dir, { recursive: true });
  const png = join(dir, "shot.png"), bin = join(dir, "data.bin"), txt = join(dir, "t.txt");
  writeFileSync(png, Buffer.from([137, 80, 78, 71]));
  writeFileSync(bin, Buffer.from([1, 2, 3]));
  writeFileSync(txt, "hi");
  const list = validateAttachments(appRoot, [{ path: png }, { path: bin, kind: "other" }, { path: txt }]);
  assert.deepEqual(list.map(a => a.kind), ["image", "other", "file"]);
  const text = describeAttachments(list);
  assert.match(text, /native image input/);
  assert.match(text, /stored by path only/);
  assert.match(text, /read it with read_file/);
  assert.equal(nativeAttachments(list).length, 1);
  assert.throws(() => validateAttachments(appRoot, [{ path: join(appRoot, "outside.txt") }]), /missing/);
  const outside = join(root, "outside-inbox.txt");
  writeFileSync(outside, "x");
  assert.throws(() => validateAttachments(appRoot, [{ path: outside }]), /not a file in the myDot inbox/);
  assert.throws(() => validateAttachments(appRoot, Array(INBOX_LIMITS.count + 1).fill({ path: txt })), /Too many/);
  assert.equal(isInboxRead({ kind: "read", path: txt }, appRoot), true);
  assert.equal(isInboxRead({ kind: "read", path: outside }, appRoot), false);
  assert.equal(isInboxRead({ kind: "write", path: txt }, appRoot), false);
  assert.equal(isInboxRead({ kind: "read", path: txt, managed: true }, appRoot), false);
});

test("read_file reads a large file in sequential chunks without splitting characters", () => {
  const home = join(root, "home3");
  rmSync(home, { recursive: true, force: true });
  const appRoot = join(home, "myDot");
  mkdirSync(join(home, ".copilot", "instructions"), { recursive: true });
  const text = ("Línea één — wiki ✓ " + "x".repeat(40) + "\n").repeat(520);
  const file = join(home, ".copilot", "instructions", "wiki-first.instructions.md");
  writeFileSync(file, text);
  const size = Buffer.byteLength(text);
  assert.ok(size > 30000);
  const progress = new ContractProgress();
  let offset = 0, assembled = "";
  for (let i = 0; i < 20; i++) {
    const chunk = readTextFile(file, home, appRoot, offset);
    assert.equal(chunk.ok, true);
    assert.ok(JSON.stringify(chunk).length < 24000);
    assert.equal(chunk.bytes, size);
    progress.note(chunk);
    assembled += chunk.content;
    if (chunk.eof) { assert.equal(chunk.nextOffset, null); break; }
    assert.ok(chunk.nextOffset > offset);
    offset = chunk.nextOffset;
  }
  assert.equal(assembled, text);
  assert.equal(progress.complete, true);
  const partial = new ContractProgress();
  partial.note(readTextFile(file, home, appRoot, 0));
  assert.equal(partial.complete, false);
  const gap = new ContractProgress();
  gap.note(readTextFile(file, home, appRoot, 20000));
  assert.equal(gap.complete, false);
  assert.equal(readTextFile(file, home, appRoot, size + 1).error.code, "bad-offset");
  assert.equal(readTextFile(file, home, appRoot, 0, 999999).length <= 20480, true);
});

test("read_file can read inbox and worker workspaces even outside the profile folder", () => {
  const home = join(root, "home4");
  const appRoot = join(root, "app4");
  rmSync(home, { recursive: true, force: true });
  rmSync(appRoot, { recursive: true, force: true });
  mkdirSync(home, { recursive: true });
  mkdirSync(join(appRoot, "data", "inbox", "a"), { recursive: true });
  mkdirSync(join(appRoot, "data", "workspaces", "t1"), { recursive: true });
  mkdirSync(join(appRoot, "data", "copilot"), { recursive: true });
  writeFileSync(join(appRoot, "data", "inbox", "a", "note.txt"), "inbox");
  writeFileSync(join(appRoot, "data", "workspaces", "t1", "out.md"), "result");
  writeFileSync(join(appRoot, "data", "copilot", "x.txt"), "secret");
  assert.equal(readTextFile(join(appRoot, "data", "inbox", "a", "note.txt"), home, appRoot).content, "inbox");
  assert.equal(readTextFile(join(appRoot, "data", "workspaces", "t1", "out.md"), home, appRoot).content, "result");
  assert.equal(listDirectory(join(appRoot, "data", "workspaces"), home, appRoot).entries[0].name, "t1");
  assert.equal(readTextFile(join(appRoot, "data", "copilot", "x.txt"), home, appRoot).error.code, "out-of-scope");
});

test("images are recognized by signature even when saved with a .bin name", () => {
  const appRoot = join(root, "sniffroot");
  rmSync(appRoot, { recursive: true, force: true });
  const dir = join(appRoot, "data", "inbox", "s");
  mkdirSync(dir, { recursive: true });
  const png = join(dir, "clipboard PNG.bin");
  writeFileSync(png, Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 0]));
  assert.equal(sniffImageMime(png), "image/png");
  const [item] = validateAttachments(appRoot, [{ path: png, kind: "other" }]);
  assert.equal(item.kind, "image");
  assert.equal(nativeAttachments([item]).length, 1);
});

test("task_status listing is compact and filterable; detail is capped and paged", () => {
  const now = Date.now();
  const tasks = Array.from({ length: 60 }, (_, i) => ({
    id: `id-${i}`, title: `Worker ${i}`, state: i % 3 === 0 ? "running" : i % 3 === 1 ? "cancelled" : "result-ready",
    objective: "o".repeat(2000), result: "r".repeat(5000), updated: new Date(now + i * 1000).toISOString()
  }));
  const report = () => ({ lastActivityAt: "t", idleSeconds: 5, possiblyStalled: false });
  const all = taskListing(tasks, report);
  assert.equal(all.shown, 25);
  assert.equal(all.matched, 60);
  assert.equal(all.tasks[0].id, "id-59");
  assert.ok(JSON.stringify(all).length < 12000);
  assert.ok(all.tasks[0].resultSnippet.length <= 160);
  assert.equal(taskListing(tasks, report, { state: "active", limit: 100 }).matched, 20);
  assert.equal(taskListing(tasks, report, { state: "finished" }).matched, 40);
  assert.equal(taskListing(tasks, report, { state: "cancelled,running", limit: 100 }).matched, 40);
  const big = { ...tasks[0], result: "r".repeat(50000), log: "l".repeat(200000) };
  const detail = taskDetail(big, { recent: Array(100).fill({ t: "x", kind: "tool", summary: "s".repeat(500) }) });
  assert.ok(JSON.stringify(detail).length < 24500);
  assert.equal(detail.resultNextOffset, detail.result.length);
  assert.equal(taskDetail(big, { recent: [] }, { resultOffset: 49000 }).resultNextOffset, null);
});

test("old task titles are normalized, human titles are kept and finished tasks are clearable", () => {
  assert.equal(normalizeTitle("Title: Audit quota tracker"), "Audit quota tracker");
  assert.equal(normalizeTitle("**Title:** Audit quota tracker"), "Audit quota tracker");
  assert.equal(normalizeTitle("Title-case converter"), "Title-case converter");
  const directory = join(root, "backfill");
  rmSync(directory, { recursive: true, force: true });
  mkdirSync(directory, { recursive: true });
  const mk = (id, title, state, objective) => ({ id, title, state, objective, harness: "copilot-cli", connectors: [], created: "2026-01-01", updated: "2026-01-01", result: "", log: "", workspace: join(directory, id) });
  writeFileSync(join(directory, "tasks.json"), JSON.stringify([
    mk("aaaa1111", "Read C:\\x first", "result-ready", "Read C:\\x first. Extra."),
    mk("bbbb2222", "", "cancelled", "Check the billing export"),
    mk("c", "Good name", "failed", "x"),
    { ...mk("cccc3333", "My own rename", "result-ready", "y"), titleSource: "human" }
  ]));
  const ledger = new Ledger(directory);
  assert.equal(ledger.get("aaaa1111").title, "Read C:\\x first");
  assert.equal(typeof ledger.get("bbbb2222").title, "string");
  assert.equal(ledger.get("c").title, "Good name");
  assert.equal(ledger.get("cccc3333").title, "My own rename");
  ledger.update("cccc3333", { state: "running" });
  assert.deepEqual(ledger.clearFinished().sort(), ["aaaa1111", "bbbb2222", "c"]);
  assert.deepEqual(new Ledger(directory).tasks.map(t => t.id), ["cccc3333"]);
  assert.match(coordinatorConfig(COORDINATOR_TOOLS.map(name => ({ name })), "", () => false, root).systemMessage.content, /NEVER dispatch a worker merely to look at/);
});