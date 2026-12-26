// Supervisor-model check: asks the signed-in account's model for one tiny reply so a build that cannot reach its model is caught
// at its first start (and before release) instead of when the user speaks. Sends no user data; the reply text is not kept.

const UNAVAILABLE = /not available|not found|unsupported|not enabled|no access|access denied|forbidden|unauthori[sz]ed|\b40[134]\b|policy|subscription|entitle/i;

/**
 * Classifies a failed model check.
 * @param {unknown} error The error thrown by session creation or the reply.
 * @returns {{ok:false, code:"model-unavailable"|"model-check-error", hard:boolean, message:string}} hard is true when the account/model itself is the
 *   problem (so a new build must not stay installed); false for timeouts and transport errors that say nothing about the model.
 */
export function classifyModelFailure(error) {
  const text = String(error?.message ?? error ?? "unknown error").replace(/\s+/g, " ").slice(0, 300);
  if (UNAVAILABLE.test(text)) return { ok: false, code: "model-unavailable", hard: true, message: `The supervisor model is not available to the signed-in Copilot account: ${text}` };
  return { ok: false, code: "model-check-error", hard: false, message: `The supervisor model check could not finish: ${text}` };
}

/**
 * Runs the check through an engine: opens a tool-less locked-down session, requests a one-word reply and closes it.
 * @param {{createSession:Function}} engine An engine satisfying the contract.
 * @param {{cwd:string, system:string, timeoutMs?:number}} options Working folder, system text and reply timeout (default 90 s).
 * @returns {Promise<{ok:true, code:"ok", hard:false, message:string}|ReturnType<typeof classifyModelFailure>>} Never throws.
 */
export async function checkSupervisorModel(engine, { cwd, system, timeoutMs = 90000 }) {
  let session;
  let eventError = "";
  try {
    session = await engine.createSession({
      cwd, system: { mode: "replace", text: system }, tools: [], builtins: "none",
      onPermission: async () => ({ allow: false, feedback: "No tools are available during the model check." }),
      onEvent: event => { if (event.type === "error") eventError = event.message; }
    });
    const reply = await session.sendAndWait({ text: "Reply with the single word OK." }, timeoutMs);
    if (eventError) return classifyModelFailure(eventError);
    if (!String(reply?.text ?? "").trim()) return { ok: false, code: "model-check-error", hard: false, message: "The supervisor model returned an empty reply." };
    return { ok: true, code: "ok", hard: false, message: "The supervisor model answered." };
  } catch (error) {
    return classifyModelFailure(eventError || error);
  } finally {
    try { await session?.close(); } catch { /* the check is over; a failed disconnect changes nothing */ }
  }
}
