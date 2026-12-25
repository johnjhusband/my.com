/* Screen tools: screen_windows and screen_look for the supervisor, delivering locally redacted screenshots as images. */
import { validateAttachments, nativeAttachments } from "./inbox.mjs";

// Backlog B2 tools. The app captures the screen and redacts it locally; this layer only receives the finished, redacted file
// (inside data\inbox\screens) and hands it to the requesting engine session as an image. No unredacted capture exists on disk.
/** Names of the supervisor screen tools. */
export const SCREEN_TOOL_NAMES = ["screen_windows", "screen_look"];

/** Prompt text explaining the screen tools and their local redaction to the supervisor. */
export const SCREEN_PROMPT = `
Seeing the screen: screen_windows lists visible windows (blocked ones are hidden); screen_look takes a screenshot of the whole screen (scope "screen") or one window (scope "window" with window = part of its title or its process name) and delivers it to you as an image in your next message (or to a worker when you pass task). The app checks every screenshot locally first and blacks out password fields, whole windows on the blocklist (they are still sent, as black) and known secret shapes (emails, card numbers, tokens, key prefixes, 'password:' values). If the returned note says the OCR check did not run, text secrets were not looked for. Black boxes are redactions, not bugs. Other private content that those checks cannot recognise is not redacted, so look only when it helps the task, and never try to read the unredacted pixels some other way.`;

/**
 * Builds the screen tool definitions as [name, description, parameter schema, required names, async handler] tuples.
 * screen_look asks the app to capture, validates the redacted image as an inbox attachment and delivers it to the supervisor or a resolved worker.
 * Handlers return {ok: true, ...} or {ok: false, error} (codes screen-error, bad-task, bad-image, delivery-failed).
 * @param {object} deps
 * @param {string} deps.root myDot root.
 * @param {(action: string, args: object, channel: string, timeoutMs: number) => Promise<any>} deps.appCall Calls the Windows app.
 * @param {(text: string, attachments: object[]) => Promise<void>} deps.sendToSupervisor
 * @param {(worker: string, text: string, attachments: object[]) => Promise<{ok?: boolean}|void>} deps.sendToWorker
 * @param {(task: string) => string} deps.resolveWorker Resolves a task id/prefix/title to a worker id; throws if none.
 * @returns {Array} Tool tuples.
 */
export function createScreenTools({ root, appCall, sendToSupervisor, sendToWorker, resolveWorker }) {
  const fail = (code, message) => ({ ok: false, error: { code, message } });
  const call = async (action, args) => {
    try { return { value: await appCall(action, args, "screen", 90000) }; }
    catch (error) { return { error: fail("screen-error", error instanceof Error ? error.message : String(error)) }; }
  };
  const tools = [
    ["screen_windows", "List visible windows (process, title, position, size). Windows on the privacy blocklist show as blocked with no title.", {}, [],
      async () => { const r = await call("windows", {}); return r.error ?? { ok: true, ...r.value }; }],
    ["screen_look", "Take a screenshot of the whole screen or one window, check it locally for passwords and other private content, black that out, and deliver ONLY the redacted image as an image you can view. For the supervisor it arrives as your next message; with task it goes to that running or warm worker. Anything the local checks cannot recognise (names, prose, photos) is not redacted.",
      { scope: { type: "string", enum: ["screen", "window"], description: "screen = every monitor; window = one window." },
        window: { type: "string", description: "For scope window: part of the title or the process name." },
        task: { type: "string", description: "Optional worker task ID, prefix or title to send the image to instead of yourself." },
        note: { type: "string", description: "Optional: what you want to check in the image (max 500 characters)." } }, ["scope"],
      async ({ scope, window, task, note }) => {
        let worker = null;
        if (task) { try { worker = resolveWorker(task); } catch (error) { return fail("bad-task", error instanceof Error ? error.message : String(error)); } }
        const r = await call("look", { scope, window });
        if (r.error) return r.error;
        let attachment;
        try {
          [attachment] = validateAttachments(root, [{ path: r.value.path, kind: "image" }]);
          if (!nativeAttachments([attachment]).length) throw new Error("The redacted image is too large for the model.");
        } catch (error) { return fail("bad-image", error instanceof Error ? error.message : String(error)); }
        const text = `[myDot screenshot] ${r.value.kind === "window" ? `Window "${r.value.target}"` : "Full screen"}, redacted locally (${Object.entries(r.value.redacted ?? {}).map(([k, v]) => `${k} x${v}`).join(", ") || "nothing matched"}). Black boxes are redactions.${note ? ` Requested check: ${String(note).slice(0, 500)}` : ""}`;
        try {
          if (worker) {
            const sent = await sendToWorker(worker, text, nativeAttachments([attachment]));
            if (sent?.ok === false) return sent;
          } else await sendToSupervisor(text, nativeAttachments([attachment]));
        } catch (error) { return fail("delivery-failed", error instanceof Error ? error.message : String(error)); }
        return { ok: true, delivered: worker ? `worker ${worker}` : "supervisor (arrives as the next message)", kind: r.value.kind, target: r.value.target, width: r.value.width, height: r.value.height, redacted: r.value.redacted, blocked: r.value.blocked, note: r.value.note };
      }]
  ];
  return tools;
}
