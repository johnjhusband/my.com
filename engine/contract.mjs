// The engine contract: the only surface through which the shared runtime (runtime\host.mjs) talks to an AI engine.
// An engine module (engine\<id>\index.mjs) exports `manifest` and `createEngine(context)`.
//
// Engine:
//   manifest            { id, displayName, harnessId, harnessDescription, capabilities, connectors:boolean }
//   start()             -> { pinnedLogin?, ok, code?, message? }   prepares the backend and checks the sign-in; the shape
//                                                              the app's "auth" event carries; never contains a secret
//   promptParts         object of wording fragments for core.supervisorPrompt (see engine\copilot\prompts.mjs)
//   startupContractPath(root, home) -> string | null          the startup contract file the supervisor reads, if any
//   extraReadPaths(root, home) -> string[]                    extra files the supervisor's read_file may open
//   stop()              -> void
//   verifyModel()       -> { ok, code, hard, message }       optional; one tiny real reply from the supervisor model. Never throws; hard=true
//                                                              means the account/model is unusable (a new build must not stay installed)
//   hasSession(id)      -> boolean                           a saved session for this id exists on disk
//   createSession(spec) -> Session                           spec.id is the caller-chosen id when the engine supports it
//   resumeSession(id, spec) -> Session
//   transcripts         { conversations(data, root), sessionEvents(data, id) } normalized events, see below
//   connectorNames()    -> string[]                          connectors this engine could offer (empty when none)
//   registeredConnectors() -> string[]                       connectors currently registered and eligible
//   checkConnectors(names) -> void                           throws when a requested connector is not eligible
//   workerNotes()       -> string                            engine specific lines appended to the worker system prompt
//   authSettings        { label, load(data), save(data, value) } | null   a pinned account the UI may edit
//
// SessionSpec:
//   { cwd, additionalDirs?, system:{mode:"replace"|"append", text}, tools:[{name,description,parameters,handler}],
//     builtins:"none"|"worker", excludeBuiltins?:string[], connectors?:string[], discoverConfig:boolean,
//     onPermission(request) -> {allow, feedback?, human?} | Promise, onEvent(normalizedEvent) }
// Session:
//   id, send({text, attachments?, mode?}), sendAndWait({text, attachments?}, timeoutMs) -> {text},
//   abort(), close(), toolInventory() -> Promise<string[]>
//
// Normalized events (the host never sees vendor events):
//   {type:"user", id, text, timestamp}
//   {type:"assistant", id, text, timestamp, agentId?}      agentId set means sub-agent chatter, ignored by the UI
//   {type:"tool-start", callId, name, args}
//   {type:"tool-end", callId, name?, success}
//   {type:"idle", aborted?:boolean, mode?:string}           a turn ended
//   {type:"error", message}
//   transcript entries also carry {type:"start", cwd, timestamp} for the session's first event
//
// Normalized permission request: the vendor request fields are kept (the approval UI renders them) plus
//   {kind:"read"|"write"|"shell"|"mcp"|"url"|"other", callId, managed:boolean, path?, toolName?, fullCommandText?}
// `managed` marks requests no allow-all toggle may approve (vendor "managed approval"/sandbox bypass).

/** Function members every engine object must provide (in addition to manifest, promptParts, startupContractPath and transcripts). @type {string[]} */
export const ENGINE_METHODS = ["start", "stop", "hasSession", "createSession", "resumeSession", "connectorNames", "registeredConnectors", "checkConnectors", "workerNotes"];
/** Function members every engine session object must provide (plus a truthy `id`). @type {string[]} */
export const SESSION_METHODS = ["send", "sendAndWait", "abort", "close", "toolInventory"];
/** The set of normalized event types an engine may emit. @type {Set<string>} */
export const EVENT_TYPES = new Set(["user", "assistant", "tool-start", "tool-end", "idle", "error", "start"]);

/**
 * Validates that an object satisfies the engine contract.
 * @param {object} engine Candidate engine returned by an engine module's createEngine.
 * @returns {object} The same engine; throws an Error listing the missing members otherwise.
 */
export function assertEngine(engine) {
  const missing = [];
  if (!engine?.manifest?.id || !engine.manifest.harnessId) missing.push("manifest");
  if (!engine?.promptParts?.identity) missing.push("promptParts");
  if (typeof engine?.startupContractPath !== "function") missing.push("startupContractPath");
  for (const name of ENGINE_METHODS) if (typeof engine?.[name] !== "function") missing.push(name);
  for (const name of ["conversations", "sessionEvents"]) if (typeof engine?.transcripts?.[name] !== "function") missing.push(`transcripts.${name}`);
  if (missing.length) throw new Error(`Engine ${engine?.manifest?.id ?? "(unknown)"} does not satisfy the contract: ${missing.join(", ")}`);
  return engine;
}

/**
 * Validates that an object satisfies the session contract.
 * @param {object} session Candidate session.
 * @returns {object} The same session; throws an Error listing the missing members otherwise.
 */
export function assertSession(session) {
  const missing = SESSION_METHODS.filter(name => typeof session?.[name] !== "function");
  if (!session?.id) missing.push("id");
  if (missing.length) throw new Error(`Session does not satisfy the contract: ${missing.join(", ")}`);
  return session;
}

/**
 * Validates that a value is a normalized engine event (its type is in EVENT_TYPES).
 * @param {{type:string}} event Candidate event.
 * @returns {object} The same event; throws an Error otherwise.
 */
export function assertEvent(event) {
  if (!event || !EVENT_TYPES.has(event.type)) throw new Error(`Not a normalized engine event: ${JSON.stringify(event)?.slice(0, 120)}`);
  return event;
}
