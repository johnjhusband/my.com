// Tests the Claude engine: edition values, API-key refusal, no bypass mode, canUseTool routing, result/error handling, attachments and schema conversion.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, rmSync, mkdirSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { assertEngine, assertSession } from "../engine/contract.mjs";
import { loadEdition } from "../engine/edition.mjs";
import { createEngine, makeCanUseTool, normalizeRequest, resultError, normalizeMessage, permissionKind } from "../engine/claude/index.mjs";
import { jsonSchemaToZod } from "../engine/claude/schema.mjs";
import { supervisorPrompt } from "../runtime/core.mjs";
import { CLAUDE_PROMPT_PARTS } from "../engine/claude/prompts.mjs";

const repo = fileURLToPath(new URL("../", import.meta.url));
const UUID = "11111111-2222-4333-8444-555555555555";

// A recording zod stand-in: every constructor returns a chainable node that remembers its kind.
const z = new Proxy({}, { get: (_t, kind) => kind === "then" ? undefined : (...args) => {
  const node = { kind, args, optional: () => ({ ...node, optional: true }), describe: d => ({ ...node, d }), int: () => node, passthrough: () => node };
  return node;
} });

// A scripted stand-in for the Claude Agent SDK: one scripted reply per user message, with the real message shapes.
function fakeSdk(replies = []) {
  const calls = { queries: [], messages: [], interrupts: 0, closed: 0 };
  return {
    calls,
    tool: (name, description, shape, handler) => ({ name, description, shape, handler }),
    createSdkMcpServer: o => ({ type: "sdk", name: o.name, instance: { tools: o.tools } }),
    query({ prompt, options }) {
      calls.queries.push({ options, prompt });
      let index = 0;
      const iterator = prompt[Symbol.asyncIterator]();
      async function* run() {
        yield { type: "system", subtype: "init", apiKeySource: "none", session_id: options.sessionId ?? options.resume };
        for (;;) {
          const next = await iterator.next();
          if (next.done) return;
          calls.messages.push(next.value);
          const script = typeof replies === "function" ? replies(next.value, options, index) : replies[index];
          index++;
          for (const message of script ?? [{ type: "assistant", uuid: `u${index}`, message: { content: [{ type: "text", text: "ok" }] }, parent_tool_use_id: null },
            { type: "result", subtype: "success", is_error: false, result: "ok" }]) yield await (typeof message === "function" ? message(options) : message);
        }
      }
      const generator = run();
      generator.interrupt = async () => { calls.interrupts++; };
      generator.close = () => { calls.closed++; iterator.return?.(); };
      generator.initializationResult = async () => ({ tools: [{ name: "mcp__mydot__ping" }] });
      return generator;
    }
  };
}

function setup(replies, env = {}) {
  const dir = mkdtempSync(join(tmpdir(), "mydot-claude-"));
  const data = join(dir, "data");
  mkdirSync(data);
  const sdk = fakeSdk(replies);
  const engine = createEngine({ root: dir, data, home: dir, env, sdk, z });
  return { dir, data, sdk, engine, done: () => rmSync(dir, { recursive: true, force: true }) };
}

const spec = (extra = {}) => ({ cwd: "C:\\work", tools: [], builtins: "all", system: { mode: "append", text: "S" }, onPermission: async () => ({ allow: false }), onEvent() {}, ...extra });

test("claude edition: values, contract and prompt wording", () => {
  const edition = loadEdition(repo, { MYDOT_EDITION: "claude" });
  assert.equal(edition.engine, "claude");
  assert.deepEqual(edition.wake.names, ["Claude"]);
  assert.equal(edition.connectors, false);
  assert.notEqual(edition.singleInstance.mutex, "Local\\myDot.Resident");
  const text = supervisorPrompt("", repo, CLAUDE_PROMPT_PARTS, "H:\\home");
  assert.match(text, /Your name is Claude/);
  assert.doesNotMatch(text, /Cortana|Court Anna|copilot|workiq|Microsoft 365/i);
  const { dir, engine, done } = setup();
  try {
    assertEngine(engine);
    assert.equal(engine.startupContractPath(dir), join(dir, "docs", "CLAUDE-ONBOARDING.md"));
    assert.deepEqual(engine.connectorNames(), []);
    assert.throws(() => engine.checkConnectors(["workiq"]), /no connectors/);
  } finally { done(); }
});

test("claude start refuses API-key environments and never reports a token", async () => {
  const keyed = setup(undefined, { ANTHROPIC_API_KEY: "sk-test-not-real" });
  try {
    const started = await keyed.engine.start();
    assert.equal(started.ok, false);
    assert.equal(started.code, "api-key-set");
    assert.doesNotMatch(JSON.stringify(started), /sk-test/);
  } finally { keyed.done(); }
  const clean = setup();
  try { assert.equal((await clean.engine.start()).ok, true); } finally { clean.done(); }
});

test("claude sessions never use bypass mode, drop key variables and resume by id", async () => {
  const { engine, sdk, data, done } = setup(undefined, { PATH: "p", ANTHROPIC_API_KEY: "sk-test", ANTHROPIC_AUTH_TOKEN: "t", CLAUDE_CODE_USE_BEDROCK: "1" });
  try {
    const events = [];
    const supervisor = await engine.createSession(spec({ id: UUID, builtins: "none", system: { mode: "replace", text: "SUP" }, onEvent: e => events.push(e),
      tools: [{ name: "ping", description: "d", parameters: { type: "object", properties: { n: { type: "integer" }, tag: { type: "string", enum: ["a"] } }, required: ["n"] }, handler: async a => ({ got: a }) }] }));
    assertSession(supervisor);
    assert.equal(supervisor.id, UUID);
    const reply = await supervisor.sendAndWait({ text: "hello" }, 5000);
    assert.equal(reply.text, "ok");
    const options = sdk.calls.queries[0].options;
    assert.equal(options.permissionMode, "default");
    assert.equal(options.allowDangerouslySkipPermissions, undefined);
    assert.deepEqual(options.settingSources, []);
    assert.deepEqual(options.tools, []);
    assert.equal(options.sessionId, UUID);
    assert.equal(options.systemPrompt, "SUP");
    assert.deepEqual(options.allowedTools, ["mcp__mydot__*"]);
    assert.equal(options.strictMcpConfig, true);
    assert.deepEqual(Object.keys(options.env).sort(), ["PATH"]);
    const server = options.mcpServers.mydot.instance.tools[0];
    assert.equal(server.shape.n.kind, "number");
    assert.equal(server.shape.tag.optional, true);
    assert.deepEqual(JSON.parse((await server.handler({ n: 2 })).content[0].text), { got: { n: 2 } });
    assert.deepEqual(events.map(e => e.type), ["user", "assistant", "idle"]);
    assert.deepEqual(await supervisor.toolInventory(), ["mcp__mydot__ping"]);

    const worker = await engine.resumeSession(UUID, spec());
    await worker.sendAndWait({ text: "again" }, 5000);
    const resumed = sdk.calls.queries[1].options;
    assert.equal(resumed.resume, UUID);
    assert.equal(resumed.sessionId, undefined);
    assert.deepEqual(resumed.tools, { type: "preset", preset: "claude_code" });
    assert.deepEqual(resumed.systemPrompt, { type: "preset", preset: "claude_code", append: "S" });
    assert.ok(engine.hasSession(UUID));
    assert.ok(engine.transcripts.sessionEvents(data, UUID).some(e => e.type === "assistant"));
  } finally { done(); }
});

test("canUseTool: supervisor can only call host tools; workers route everything else to onPermission", async () => {
  const asked = [];
  const open = makeCanUseTool({ builtins: "none", onPermission: async r => { asked.push(r); return { allow: true }; } });
  assert.equal((await open("mcp__mydot__ping", { a: 1 }, { mcpServer: { name: "mydot", source: "sdk" } })).behavior, "allow");
  assert.equal((await open("mcp__mydot__ping", {}, { mcpServer: { name: "mydot", source: "user" } })).behavior, "deny");
  assert.equal((await open("Bash", { command: "dir" }, {})).behavior, "deny");
  assert.equal(asked.length, 0);

  const worker = makeCanUseTool({ builtins: "all", onPermission: async r => { asked.push(r); return r.kind === "read" ? { allow: true } : { allow: false, feedback: "no thanks" }; } });
  const bash = await worker("Bash", { command: "rm x" }, { toolUseID: "t1" });
  assert.deepEqual(bash, { behavior: "deny", message: "no thanks" });
  assert.equal((await worker("Read", { file_path: "C:\\a\\b.txt" }, { toolUseID: "t2" })).behavior, "allow");
  assert.equal(asked[0].kind, "shell");
  assert.equal(asked[0].fullCommandText, "rm x");
  assert.equal(asked[0].callId, "t1");
  assert.equal(asked[0].managed, false);
  assert.equal(asked[1].resolvedPath, "C:\\a\\b.txt");
  assert.equal(permissionKind("Write"), "write");
  assert.equal(permissionKind("WebFetch"), "url");
  assert.equal(permissionKind("mcp__x__y"), "mcp");
  assert.equal(normalizeRequest("Weird", {}).kind, "other");
});

test("claude results: is_error wins over subtype success, errors reject, abort reports aborted idle", async () => {
  assert.equal(resultError({ type: "result", subtype: "success", is_error: false, result: "fine" }), null);
  assert.match(resultError({ type: "result", subtype: "success", is_error: true, result: "Credit balance too low" }), /Credit balance/);
  assert.match(resultError({ type: "result", subtype: "error_max_turns", errors: ["too many"] }), /too many/);
  assert.deepEqual(normalizeMessage({ type: "assistant", uuid: "a", parent_tool_use_id: null, error: "authentication_failed", message: { content: [{ type: "text", text: "" }] } }).map(e => e.type), ["error"]);
  const events = normalizeMessage({ type: "assistant", uuid: "a", parent_tool_use_id: "p", message: { content: [{ type: "text", text: "hi" }, { type: "tool_use", id: "c1", name: "Bash", input: { command: "x" } }] } });
  assert.deepEqual(events.map(e => [e.type, e.agentId]), [["assistant", "p"], ["tool-start", "p"]]);
  assert.deepEqual(normalizeMessage({ type: "user", parent_tool_use_id: null, message: { content: [{ type: "tool_result", tool_use_id: "c1", is_error: true }] } }),
    [{ type: "tool-end", callId: "c1", success: false, agentId: undefined }]);

  const failing = setup([[{ type: "result", subtype: "success", is_error: true, result: "Not logged in" }]]);
  try {
    const events2 = [];
    const session = await failing.engine.createSession(spec({ onEvent: e => events2.push(e) }));
    await assert.rejects(session.sendAndWait({ text: "x" }, 5000), /Not logged in/);
    assert.ok(events2.some(e => e.type === "error" && /sign in with the Claude Code CLI/.test(e.message)));
    assert.equal(events2.at(-1).type, "idle");
    assert.ok(failing.engine.transcripts.conversations(failing.data, "C:\\work").length === 1);
  } finally { failing.done(); }

  const hold = setup(() => [async () => { await new Promise(r => setTimeout(r, 100)); return { type: "result", subtype: "error_during_execution", is_error: true, errors: ["interrupted"] }; }]);
  try {
    const seen = [];
    const session = await hold.engine.createSession(spec({ onEvent: e => seen.push(e) }));
    await session.send({ text: "go" });
    await session.abort();
    await new Promise(r => setTimeout(r, 250));
    assert.equal(hold.sdk.calls.interrupts, 1);
    assert.equal(seen.find(e => e.type === "idle").aborted, true);
    await hold.engine.stop();
    assert.equal(hold.sdk.calls.closed, 1);
  } finally { hold.done(); }
});

test("attachments become image blocks and path notes", async () => {
  const { engine, sdk, done } = setup();
  try {
    const session = await engine.createSession(spec());
    await session.sendAndWait({ text: "look", attachments: [{ type: "blob", data: "QQ==", mimeType: "image/png" }, { type: "file", path: "C:\\x\\y.txt" }] }, 5000);
    const message = sdk.calls.messages[0];
    assert.deepEqual(message.message.content[0], { type: "image", source: { type: "base64", media_type: "image/png", data: "QQ==" } });
    assert.match(message.message.content[1].text, /look\n\[Attached file: C:\\x\\y.txt\]/);
  } finally { done(); }
});

test("json schema subset converts to a zod shape", () => {
  const shape = jsonSchemaToZod(z, { type: "object", properties: { a: { type: "string", description: "d" }, b: { type: "array", items: { type: "string" } }, c: { type: "boolean" } }, required: ["a"] });
  assert.equal(shape.a.kind, "string");
  assert.equal(shape.b.optional, true);
  assert.equal(shape.c.optional, true);
});
