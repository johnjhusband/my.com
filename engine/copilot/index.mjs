// GitHub Copilot engine adapter: wraps @github/copilot-sdk behind the engine contract (pinned-account auth,
// session configuration, permission and event normalization).
import { CopilotClient, createAttributedResult } from "@github/copilot-sdk";
import { join } from "node:path";
import { homedir } from "node:os";
import { loadPinnedLogin, migratePinnedLogin, resolvePinnedToken, sanitizedEnvironment, checkIdentity, authStatus } from "./auth.mjs";
import { checkSupervisorModel } from "./model-check.mjs";
import { CONNECTOR_NAMES, workerProfile } from "./connectors.mjs";
import { COPILOT_PROMPT_PARTS, contractPath } from "./prompts.mjs";
import { sessionEvents, hasSession, conversations } from "./transcript.mjs";

// The GitHub Copilot engine: the only module (with its sibling files) that imports @github/copilot-sdk. Everything the
// 0.15.7 host did directly with the SDK lives here; the shared runtime sees only the contract in engine\contract.mjs.
/** Engine manifest for the contract (id, display names, capabilities; connectors are supported). */
export const manifest = {
  id: "copilot",
  displayName: "GitHub Copilot",
  harnessId: "copilot-cli",
  harnessDescription: "Isolated GitHub Copilot runtime workers; live output and individual approvals in myDot.",
  connectors: true,
  capabilities: { attachments: "native", resumeById: true }
};

const human = { source: "human_response", responseCapability: "interactive", surface: "sdk", outcome: "prompted_user" };

/**
 * Converts an SDK permission request to the contract's shape.
 * @param {object} raw Vendor permission request.
 * @returns {object} The request plus `callId` (from toolCallId) and `managed` (true when managed approval or sandbox bypass is required).
 */
export function normalizeRequest(raw) {
  return { ...raw, callId: raw.toolCallId, managed: Boolean(raw.managedApprovalRequired || raw.requestSandboxBypass) };
}

/**
 * Converts an SDK session event to a normalized engine event.
 * @param {{type:string,id?:string,timestamp?:string,agentId?:string,data?:object}} event Vendor event.
 * @returns {object|null} Normalized user/assistant/tool-start/tool-end/idle/error event, or null when the type is not handled.
 */
export function normalizeEvent(event) {
  const data = event.data ?? {};
  switch (event.type) {
    case "user.message": return { type: "user", id: event.id, text: data.content, timestamp: event.timestamp };
    case "assistant.message":
      return { type: "assistant", id: event.id, text: data.content ?? "", timestamp: event.timestamp, agentId: event.agentId ?? data.agentId };
    case "tool.execution_start": return { type: "tool-start", callId: data.toolCallId, name: data.toolName, args: data.arguments, agentId: event.agentId };
    case "tool.execution_complete": return { type: "tool-end", callId: data.toolCallId, success: data.success !== false, agentId: event.agentId };
    case "session.idle": return { type: "idle", aborted: Boolean(data.aborted), mode: data.mode, agentId: event.agentId };
    case "session.error": return { type: "error", message: data.message };
    default: return null;
  }
}

// Adapts an SDK session to the contract's Session interface.
class CopilotSession {
  constructor(raw) { this.raw = raw; }
  get id() { return this.raw.sessionId; }
  send({ text, attachments, mode }) {
    const message = { prompt: text };
    if (attachments !== undefined) message.attachments = attachments;
    if (mode !== undefined) message.mode = mode;
    return this.raw.send(message);
  }
  async sendAndWait({ text, attachments }, timeoutMs) {
    const message = { prompt: text };
    if (attachments !== undefined) message.attachments = attachments;
    const reply = await this.raw.sendAndWait(message, timeoutMs);
    return { text: reply?.data?.content ?? "" };
  }
  abort() { return this.raw.abort(); }
  close() { return this.raw.disconnect(); }
  async toolInventory() {
    await this.raw.rpc.tools.initializeAndValidate();
    const metadata = await this.raw.rpc.tools.getCurrentMetadata();
    return (metadata.tools ?? []).map(t => t.name);
  }
}

/**
 * Creates the Copilot engine. Ambient GitHub tokens and OpenAI/Anthropic/provider variables are removed from the
 * child environment; sign-in is pinned to one account whose token is kept in memory only.
 * @param {{root:string, data:string, home?:string, env?:object, ClientClass?:Function, ghStatus?:Function}} context ClientClass and ghStatus (the gh account listing) are injectable for tests.
 * @returns {object} An engine satisfying engine\contract.mjs. start() returns an auth status (never a secret);
 *   sessions use a locked-down config for builtins "none" and a worker config (connectors, extra directories) otherwise;
 *   permission decisions map allow:true to approve-once and anything else to reject.
 */
export function createEngine({ root, data, home = homedir(), env = process.env, ClientClass = CopilotClient, ghStatus }) {
  const environment = sanitizedEnvironment(env);
  for (const name of Object.keys(environment))
    if (/^(OPENAI_|ANTHROPIC_|COPILOT_PROVIDER|COPILOT_MODEL|COPILOT_CLI_PATH$)/i.test(name)) delete environment[name];
  // Copilot sign-in is pinned to one named account, independent of gh's active account. The token lives only in memory
  // and goes to the SDK/CLI child (and so to every worker session); it is never written to a file or log.
  // An existing install without copilot-auth.json is migrated once to the unambiguous signed-in account; with no
  // unambiguous account nothing is pinned and start() reports a plain error rather than using whatever gh has active.
  migratePinnedLogin(data, ghStatus);
  const pinnedLogin = loadPinnedLogin(data);
  const pinned = pinnedLogin ? resolvePinnedToken(pinnedLogin) : null;
  const client = new ClientClass({
    workingDirectory: root,
    baseDirectory: join(data, "copilot"),
    gitHubToken: pinned?.ok ? pinned.token : undefined,
    useLoggedInUser: !pinned,
    logLevel: "error", env: environment
  });

  // Builds the SDK session configuration from a contract SessionSpec.
  function config(spec) {
    const lockdown = spec.builtins === "none";
    const tools = spec.tools.map(t => ({ ...t, skipPermission: true, ...(lockdown ? { defer: "never" } : {}) }));
    const base = lockdown
      ? {
        tools,
        availableTools: spec.tools.map(t => `custom:${t.name}`),
        includedBuiltinAgents: [],
        enableConfigDiscovery: false,
        enableSkills: false,
        enableFileHooks: false,
        enableHostGitOperations: false,
        enableSessionStore: false,
        enableOnDemandInstructionDiscovery: false,
        mcpServers: {}
      }
      : {
        ...workerProfile(spec.connectors ?? [], home),
        additionalDirectories: spec.additionalDirs ?? [],
        enableConfigDiscovery: true,
        enableFileHooks: false,
        excludedTools: ["ask_user"],
        tools
      };
    return {
      ...base,
      workingDirectory: spec.cwd,
      continuePendingWork: false,
      systemMessage: { mode: spec.system.mode, content: spec.system.text },
      onPermissionRequest: async raw => {
        const request = normalizeRequest(raw);
        const decision = await spec.onPermission(request);
        const result = decision?.allow === true
          ? { kind: "approve-once" }
          : { kind: "reject", feedback: decision?.feedback ?? "Not approved by the user, or the approval expired." };
        return decision?.human === true ? createAttributedResult(result, human) : result;
      },
      onEvent: raw => {
        const event = normalizeEvent(raw);
        if (event) spec.onEvent(event);
      }
    };
  }

  return {
    manifest,
    promptParts: COPILOT_PROMPT_PARTS,
    startupContractPath: (_root, h = home) => contractPath(_root, h),
    extraReadPaths: () => [],
    transcripts: {
      conversations: (d, r) => conversations(d, r),
      sessionEvents: (d, id) => sessionEvents(d, id)
    },
    async start() {
      if (!pinnedLogin) return { pinnedLogin: "", ok: false, code: "no-account", message: "No GitHub account is chosen for Copilot, and none could be picked automatically. Open Settings, choose the Copilot sign-in account, and enter the GitHub user name that has Copilot." };
      if (pinned && !pinned.ok) return authStatus(pinned);
      await client.start();
      const auth = await client.getAuthStatus();
      return authStatus(checkIdentity(pinnedLogin, auth));
    },
    stop: () => client.stop(),
    verifyModel() { return checkSupervisorModel(this, { cwd: root, system: "You are a connectivity check. Answer with one word." }); },
    hasSession: id => hasSession(data, id),
    async createSession(spec) {
      const extra = spec.id ? { sessionId: spec.id } : {};
      return new CopilotSession(await client.createSession({ ...config(spec), ...extra }));
    },
    async resumeSession(id, spec) { return new CopilotSession(await client.resumeSession(id, config(spec))); },
    connectorNames: () => [...CONNECTOR_NAMES],
    registeredConnectors: () => Object.keys(workerProfile(null, home).mcpServers),
    checkConnectors(names) { workerProfile(names, home); },
    workerNotes: () => COPILOT_PROMPT_PARTS.workerNotes
  };
}
