// Deterministic scripted engine for tests: no network, SDK or account (see the script format below).
import { existsSync, mkdirSync, readFileSync, readdirSync, appendFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { randomUUID } from "node:crypto";
import { COPILOT_PROMPT_PARTS } from "../copilot/prompts.mjs";

// A deterministic engine for tests: no network, no SDK, no account. It records every spec and message, persists a small
// transcript so resume works across host restarts, and plays scripted behaviour.
//
// Script (object, or JSON at MYDOT_FAKE_SCRIPT): { auth?:{ok,code,message}, startError?:string,
//   rules?:[{ match:"regex on the sent text", reply?:string, tools?:[{name,args,call?:{input}}],
//            permission?:{kind,path?,toolName?,managed?}, error?:string, abort?:true, delayMs?:number }] }
// With no matching rule a session replies "echo: <text>".
/** Manifest of the fake test engine (reuses the copilot-cli harness id). */
export const manifest = {
  id: "fake",
  displayName: "Fake engine (tests)",
  harnessId: "copilot-cli",
  harnessDescription: "Scripted test engine.",
  connectors: true,
  capabilities: { attachments: "native", resumeById: true }
};

const SAFE_ID = /^[a-zA-Z0-9-]+$/;

// Reads the JSON script named by MYDOT_FAKE_SCRIPT; returns {} when unset or unreadable.
function loadScript(env) {
  if (!env.MYDOT_FAKE_SCRIPT) return {};
  try { return JSON.parse(readFileSync(env.MYDOT_FAKE_SCRIPT, "utf8")); } catch { return {}; }
}

/**
 * Creates the scripted fake engine. Sessions persist user/assistant/idle events to <data>\fake\<id>.jsonl.
 * @param {{root:string, data:string, env?:object, script?:object}} context script defaults to the JSON at MYDOT_FAKE_SCRIPT.
 * @returns {object} An engine satisfying the contract plus `log` ({starts, specs, sent, aborted, closed, permissions}) for assertions.
 */
export function createEngine({ root, data, env = process.env, script = loadScript(env) }) {
  const directory = join(data, "fake");
  const log = { starts: 0, specs: [], sent: [], aborted: 0, closed: 0, permissions: [] };
  const path = id => join(directory, `${id}.jsonl`);
  const read = id => SAFE_ID.test(id ?? "") && existsSync(path(id))
    ? readFileSync(path(id), "utf8").split(/\r?\n/).filter(Boolean).map(line => JSON.parse(line))
    : [];
  const write = (id, event) => { mkdirSync(directory, { recursive: true }); appendFileSync(path(id), JSON.stringify(event) + "\n"); };

  // Session that plays the first matching script rule for each sent message (permission, tool calls, reply or error).
  class FakeSession {
    constructor(id, spec) { this.id = id; this.spec = spec; this.pending = null; this.aborted = false; }
    emit(event) {
      const full = { timestamp: new Date().toISOString(), id: randomUUID(), ...event };
      if (["user", "assistant", "idle"].includes(full.type)) write(this.id, full);
      this.spec.onEvent(full);
    }
    async turn(text) {
      this.aborted = false;
      this.emit({ type: "user", text });
      const rule = (script.rules ?? []).find(r => new RegExp(r.match).test(text));
      if (rule?.delayMs) await new Promise(r => setTimeout(r, rule.delayMs));
      if (this.aborted) { this.emit({ type: "idle", aborted: true }); return { text: "" }; }
      if (rule?.permission) {
        const request = { kind: "other", callId: randomUUID(), managed: false, ...rule.permission };
        const decision = await this.spec.onPermission(request);
        log.permissions.push({ request, decision });
        if (decision?.allow !== true) {
          this.emit({ type: "assistant", text: `denied: ${decision?.feedback ?? "not approved"}` });
          this.emit({ type: "idle" });
          return { text: `denied: ${decision?.feedback ?? "not approved"}` };
        }
      }
      for (const tool of rule?.tools ?? []) {
        const callId = randomUUID();
        this.emit({ type: "tool-start", callId, name: tool.name, args: tool.args });
        if (tool.call) {
          const handler = this.spec.tools.find(t => t.name === tool.name)?.handler;
          if (handler) await handler(tool.call.input ?? {}, { toolCallId: callId });
        }
        this.emit({ type: "tool-end", callId, name: tool.name, success: true });
      }
      if (rule?.error) { this.emit({ type: "error", message: rule.error }); return { text: "" }; }
      const reply = rule?.reply ?? `echo: ${text}`;
      this.emit({ type: "assistant", text: reply });
      this.emit({ type: "idle" });
      return { text: reply };
    }
    send({ text, attachments, mode }) {
      log.sent.push({ id: this.id, text, attachments, mode });
      void this.turn(text);
      return Promise.resolve();
    }
    sendAndWait({ text, attachments }) {
      log.sent.push({ id: this.id, text, attachments });
      return this.turn(text);
    }
    async abort() { log.aborted++; this.aborted = true; }
    async close() { log.closed++; }
    async toolInventory() { return this.spec.tools.map(t => t.name); }
  }

  const open = (id, spec) => { log.specs.push(spec); return new FakeSession(id, spec); };
  const names = ["workiq", "OneAsk-CRM"];

  return {
    manifest,
    log,
    promptParts: COPILOT_PROMPT_PARTS,
    startupContractPath: (r, home) => join(home ?? r, "fake-contract.md"),
    extraReadPaths: () => [],
    transcripts: {
      sessionEvents: (_d, id) => read(id),
      conversations: (_d, r) => existsSync(directory)
        ? readdirSync(directory).filter(f => f.endsWith(".jsonl")).map(f => f.slice(0, -6))
          .filter(id => read(id).length && (!r || resolve(r) === resolve(root)))
          .map(id => ({ id, events: read(id) }))
        : []
    },
    async start() {
      log.starts++;
      if (script.startError) throw new Error(script.startError);
      return { pinnedLogin: "fake", ok: true, code: "ok", message: "Fake engine.", ...(script.auth ?? {}) };
    },
    async stop() {},
    // Scripted model check: script.modelCheck (e.g. {ok:false, code:"model-unavailable", hard:true, message}) overrides the default success.
    async verifyModel() { return { ok: true, code: "ok", hard: false, message: "Fake model answered.", ...(script.modelCheck ?? {}) }; },
    hasSession: id => read(id).length > 0,
    async createSession(spec) { return open(spec.id ?? randomUUID(), spec); },
    async resumeSession(id, spec) { return open(id, spec); },
    connectorNames: () => [...names],
    registeredConnectors: () => [...names],
    checkConnectors(requested) {
      if (requested.some(n => !names.includes(n))) throw new Error("A requested Microsoft connector is not registered or eligible.");
    },
    workerNotes: () => "Fake engine worker notes."
  };
}
