import { randomUUID } from "node:crypto";
import { resolve } from "node:path";
import { CLAUDE_PROMPT_PARTS, contractPath } from "./prompts.mjs";
import { appendEvent, sessionEvents, hasSession, conversations } from "./transcript.mjs";
import { jsonSchemaToZod } from "./schema.mjs";

// The Claude edition's engine, on the TypeScript Claude Agent SDK. Sign-in is the user's own Claude Code login: this
// module never reads, copies or logs a token, refuses to run with an API key in the environment, and never selects the
// SDK's bypass permission mode. Every tool decision goes through the host's onPermission callback (canUseTool).
export const manifest = {
  id: "claude",
  displayName: "Claude",
  harnessId: "claude-code",
  harnessDescription: "Isolated Claude Code workers on the user's own Claude subscription; live output and individual approvals in myDot.",
  connectors: false,
  capabilities: { attachments: "images-and-paths", resumeById: true }
};

export const MCP_SERVER = "mydot";
const KEY_VARIABLES = /^(ANTHROPIC_API_KEY|ANTHROPIC_AUTH_TOKEN|CLAUDE_CODE_USE_(BEDROCK|VERTEX|FOUNDRY)|ANTHROPIC_(BEDROCK|VERTEX|FOUNDRY)_.*)$/i;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

const READ_TOOLS = new Set(["Read", "Glob", "Grep", "LS", "NotebookRead"]);
const WRITE_TOOLS = new Set(["Write", "Edit", "MultiEdit", "NotebookEdit"]);
const SHELL_TOOLS = new Set(["Bash", "PowerShell", "BashOutput", "KillShell"]);
const URL_TOOLS = new Set(["WebFetch", "WebSearch"]);

export function permissionKind(toolName) {
  if (toolName.startsWith(`mcp__`)) return "mcp";
  if (READ_TOOLS.has(toolName)) return "read";
  if (WRITE_TOOLS.has(toolName)) return "write";
  if (SHELL_TOOLS.has(toolName)) return "shell";
  if (URL_TOOLS.has(toolName)) return "url";
  return "other";
}

export function normalizeRequest(toolName, input = {}, options = {}) {
  const kind = permissionKind(toolName);
  const path = input.file_path ?? input.path ?? input.notebook_path;
  const request = { kind, toolName, callId: options.toolUseID ?? randomUUID(), managed: false, input };
  if (typeof path === "string") { request.path = path; if (resolve(path) === path) request.resolvedPath = path; }
  if (kind === "shell" && typeof input.command === "string") request.fullCommandText = input.command;
  if (kind === "url" && typeof input.url === "string") request.url = input.url;
  if (options.title) request.intention = options.title;
  return request;
}

export function isHostTool(toolName, options = {}) {
  if (!toolName.startsWith(`mcp__${MCP_SERVER}__`)) return false;
  return !options.mcpServer || (options.mcpServer.source === "sdk" && options.mcpServer.name === MCP_SERVER);
}

// Builds the canUseTool callback. The supervisor (no built-ins) can only ever call the host's own tools, whatever
// onPermission would say; a worker's other tools are decided by onPermission (the app's approval UI / allow-all).
export function makeCanUseTool(spec) {
  return async (toolName, input, options = {}) => {
    if (isHostTool(toolName, options)) return { behavior: "allow", updatedInput: input };
    if (spec.builtins === "none")
      return { behavior: "deny", message: "The supervisor cannot execute work; dispatch a worker." };
    const decision = await spec.onPermission(normalizeRequest(toolName, input, options));
    return decision?.allow === true
      ? { behavior: "allow", updatedInput: input }
      : { behavior: "deny", message: decision?.feedback ?? "Not approved by the user, or the approval expired." };
  };
}

function sanitizedEnvironment(env) {
  const clean = {};
  for (const [name, value] of Object.entries(env)) if (!KEY_VARIABLES.test(name) && value !== undefined) clean[name] = value;
  return clean;
}

export function keyVariablesPresent(env) {
  return Object.keys(env).filter(n => KEY_VARIABLES.test(n) && env[n]);
}

const textOf = content => typeof content === "string" ? content
  : (content ?? []).filter(b => b?.type === "text").map(b => b.text).join("");

export function normalizeMessage(message) {
  const events = [];
  const agentId = message.parent_tool_use_id ?? undefined;
  if (message.type === "assistant") {
    if (message.error) events.push({ type: "error", message: `Claude reported: ${message.error}` });
    const text = textOf(message.message?.content);
    if (text.trim()) events.push({ type: "assistant", id: message.uuid, text, agentId });
    for (const block of message.message?.content ?? [])
      if (block?.type === "tool_use") events.push({ type: "tool-start", callId: block.id, name: block.name, args: block.input, agentId });
  } else if (message.type === "user") {
    for (const block of Array.isArray(message.message?.content) ? message.message.content : [])
      if (block?.type === "tool_result") events.push({ type: "tool-end", callId: block.tool_use_id, success: !block.is_error, agentId });
  }
  return events;
}

// Claude can report failure inside a result whose subtype still says "success"; is_error is the truth.
export function resultError(message) {
  if (message.type !== "result") return null;
  if (message.is_error || message.subtype !== "success") {
    const detail = message.subtype === "success" ? message.result : (message.errors ?? []).join("; ") || message.subtype;
    return String(detail || "Claude ended the turn with an error.");
  }
  return null;
}

function toContent(text, attachments = []) {
  const blocks = [];
  for (const a of attachments) {
    if (a?.type === "blob" && a.data && a.mimeType) blocks.push({ type: "image", source: { type: "base64", media_type: a.mimeType, data: a.data } });
    else if (a?.type === "file" && a.path) text += `\n[Attached file: ${a.path}]`;
  }
  return blocks.length ? [...blocks, { type: "text", text }] : text;
}

class Queue {
  constructor() { this.items = []; this.waiting = null; this.closed = false; }
  push(item) { if (this.waiting) { const w = this.waiting; this.waiting = null; w({ value: item, done: false }); } else this.items.push(item); }
  close() { this.closed = true; if (this.waiting) { const w = this.waiting; this.waiting = null; w({ value: undefined, done: true }); } }
  [Symbol.asyncIterator]() {
    return { next: () => this.items.length ? Promise.resolve({ value: this.items.shift(), done: false })
      : this.closed ? Promise.resolve({ value: undefined, done: true }) : new Promise(r => { this.waiting = r; }),
    return: () => { this.close(); return Promise.resolve({ value: undefined, done: true }); } };
  }
}

export function createEngine({ root, data, home, env = process.env, sdk, z: zodInjected }) {
  let loaded = sdk;
  let zod = zodInjected;
  async function load() {
    if (loaded) return loaded;
    try { loaded = await import("@anthropic-ai/claude-agent-sdk"); }
    catch { throw Object.assign(new Error("The Claude Agent SDK is not installed. Run npm ci in the engine\\claude folder."), { code: "sdk-missing" }); }
    return loaded;
  }
  async function zodLib() { return zod ??= (await import("zod")).z; }
  const live = new Set();

  async function hostServer(spec, sdkModule) {
    if (!spec.tools?.length) return null;
    const z = await zodLib();
    const tools = spec.tools.map(t => sdkModule.tool(t.name, t.description, jsonSchemaToZod(z, t.parameters), async args => {
      try {
        const result = await t.handler(args ?? {}, { toolCallId: randomUUID() });
        return { content: [{ type: "text", text: typeof result === "string" ? result : JSON.stringify(result ?? null) }] };
      } catch (error) {
        return { content: [{ type: "text", text: String(error?.message ?? error) }], isError: true };
      }
    }));
    return sdkModule.createSdkMcpServer({ name: MCP_SERVER, version: "1.0.0", tools });
  }

  class ClaudeSession {
    constructor(id, spec, resuming) {
      this.id = id; this.spec = spec; this.resuming = resuming;
      this.queue = null; this.query = null; this.turn = null; this.abortRequested = false; this.closed = false; this.started = false;
    }
    record(event) { if (["user", "assistant", "idle"].includes(event.type)) appendEvent(data, this.id, event); }
    emit(event) { this.record(event); this.spec.onEvent(event); }

    async ensure() {
      if (this.query) return;
      const sdkModule = await load();
      const mcp = await hostServer(this.spec, sdkModule);
      const supervisor = this.spec.builtins === "none";
      const options = {
        cwd: this.spec.cwd,
        additionalDirectories: this.spec.additionalDirs ?? [],
        permissionMode: "default",
        permissionPrompts: "host",
        canUseTool: makeCanUseTool(this.spec),
        settingSources: [],
        strictMcpConfig: true,
        tools: supervisor ? [] : { type: "preset", preset: "claude_code" },
        disallowedTools: ["AskUserQuestion"],
        allowedTools: mcp ? [`mcp__${MCP_SERVER}__*`] : [],
        mcpServers: mcp ? { [MCP_SERVER]: mcp } : {},
        systemPrompt: this.spec.system?.mode === "replace" || !this.spec.system?.text
          ? (this.spec.system?.text ?? "")
          : { type: "preset", preset: "claude_code", append: this.spec.system.text },
        env: sanitizedEnvironment(env),
        persistSession: true,
        abortController: (this.controller = new AbortController()),
        ...(this.resuming || this.started ? { resume: this.id } : { sessionId: this.id })
      };
      if (this.spec.model) options.model = this.spec.model;
      this.queue = new Queue();
      this.query = sdkModule.query({ prompt: this.queue, options });
      this.started = true;
      this.pump(this.query);
    }

    async pump(query) {
      let failure = null;
      try {
        for await (const message of query) this.handle(message);
      } catch (error) {
        failure = this.abortRequested ? null : error;
      }
      if (this.query === query) { this.query = null; this.queue = null; }
      if (failure) {
        this.emit({ type: "error", message: String(failure?.message ?? failure) });
        this.emit({ type: "idle", aborted: false });
        this.settle(null, String(failure?.message ?? failure));
      } else if (this.turn) this.settle(null, "Claude stopped before finishing the turn.");
    }

    handle(message) {
      if (message.type === "system" && message.subtype === "init") {
        if (message.apiKeySource === "ANTHROPIC_API_KEY") {
          this.emit({ type: "error", message: "Claude is using an ANTHROPIC_API_KEY; this edition only uses the Claude Code sign-in." });
        }
        return;
      }
      for (const event of normalizeMessage(message)) {
        this.emit(event);
        if (event.type === "assistant" && !event.agentId && this.turn) this.turn.text += event.text;
      }
      const error = resultError(message);
      if (error) this.emit({ type: "error", message: /auth|log(?:in|ged)|credential|sign.?in/i.test(error) ? `${error} (sign in with the Claude Code CLI, then retry)` : error });
      if (message.type === "result") {
        const aborted = this.abortRequested; this.abortRequested = false;
        this.emit({ type: "idle", aborted });
        this.settle(error ? null : (message.result ?? this.turn?.text ?? ""), error);
      }
    }

    settle(text, error) {
      const turn = this.turn; this.turn = null;
      if (!turn) return;
      if (error) turn.reject(new Error(error)); else turn.resolve({ text: text ?? turn.text });
    }

    async push({ text, attachments }) {
      await this.ensure();
      this.emit({ type: "user", text });
      this.queue.push({ type: "user", message: { role: "user", content: toContent(text, attachments) }, parent_tool_use_id: null });
    }
    async send({ text, attachments }) { await this.push({ text, attachments }); }
    async sendAndWait({ text, attachments }, timeoutMs = 600000) {
      const done = new Promise((resolve, reject) => { this.turn = { text: "", resolve, reject }; });
      done.catch(() => {});
      await this.push({ text, attachments });
      let timer;
      const timeout = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error("Timed out waiting for Claude.")), timeoutMs); });
      try { return await Promise.race([done, timeout]); } finally { clearTimeout(timer); }
    }
    async abortTurn() {
      this.abortRequested = true;
      try { await this.query?.interrupt(); } catch { /* the query already ended */ }
    }
    abort() { return this.abortTurn(); }
    async close() {
      this.closed = true;
      this.queue?.close();
      try { this.query?.close?.(); } catch { /* already closed */ }
      this.controller?.abort();
      live.delete(this);
    }
    async toolInventory() {
      await this.ensure();
      try {
        const init = await this.query.initializationResult();
        return (init.tools ?? init.available_tools ?? []).map(t => t.name ?? t);
      } catch { return []; }
    }
  }

  function open(id, spec, resuming) {
    const session = new ClaudeSession(id, spec, resuming);
    if (!resuming) appendEvent(data, id, { type: "start", cwd: spec.cwd });
    live.add(session);
    return session;
  }

  return {
    manifest,
    promptParts: CLAUDE_PROMPT_PARTS,
    startupContractPath: contractPath,
    extraReadPaths: r => [resolve(r, "docs")],
    transcripts: {
      conversations: (d, r) => conversations(d, r),
      sessionEvents: (d, id) => sessionEvents(d, id)
    },
    async start() {
      const present = keyVariablesPresent(env);
      if (present.length)
        return { pinnedLogin: "Claude Code sign-in", ok: false, code: "api-key-set",
          message: `${present.join(", ")} is set. This edition uses the Claude Code sign-in only; remove it and restart.` };
      try { await load(); } catch (error) {
        return { pinnedLogin: "Claude Code sign-in", ok: false, code: error.code ?? "sdk-missing", message: error.message };
      }
      return { pinnedLogin: "Claude Code sign-in", ok: true, code: "ok", message: "Claude Code sign-in is checked when the first turn starts." };
    },
    async stop() { await Promise.all([...live].map(s => s.close())); },
    hasSession: id => hasSession(data, id),
    async createSession(spec) {
      const id = UUID.test(spec.id ?? "") ? spec.id : randomUUID();
      return open(id, spec, false);
    },
    async resumeSession(id, spec) { return open(id, spec, true); },
    connectorNames: () => [],
    registeredConnectors: () => [],
    checkConnectors(names) { if (names?.length) throw new Error("The Claude edition has no connectors."); },
    workerNotes: () => CLAUDE_PROMPT_PARTS.workerNotes
  };
}
