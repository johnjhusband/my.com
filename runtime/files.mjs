/* Scoped, read-only file access for the supervisor (read_file / list_directory) with secret-location blocking, plus persisted worker settings. */
import { readFileSync, readdirSync, statSync, realpathSync, openSync, readSync, closeSync, existsSync } from "node:fs";
import { resolve, join, relative, isAbsolute, sep } from "node:path";
import { atomicJson } from "./continuity.mjs";
import { lifecycleSettings } from "./lifecycle.mjs";

/** Default and maximum bytes returned per read_file chunk. */
export const READ_CHUNK = 16 * 1024;
export const READ_CHUNK_MAX = 20 * 1024;
/** Maximum directory entries returned by listDirectory. */
export const LIST_LIMIT = 200;

const blockedDirectories = new Set([
  ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".gh", ".config", ".nuget", ".claude", ".claude.json",
  "credentials", "protect", "vault", "user data"
]);
// Under <root>\data only these folders are readable; everything else (updates, control, conversation, transcripts, settings) is private.
const READABLE_DATA = new Set(["inbox", "workspaces"]);
const blockedFiles = /^(?:id_(?:rsa|dsa|ecdsa|ed25519)(?:\.pub)?|\.git-credentials|\.netrc|\.npmrc|\.pypirc|ntuser\.dat.*|hosts\.yml|.*\.(?:pfx|p12|kdbx|ppk)|.*(?:token|secret|credential|password)s?(?:\.[a-z0-9]+)?)$/i;

/** @returns {{ok: false, error: {code: string, message: string}}} Structured error result. */
const fail = (code, message) => ({ ok: false, error: { code, message } });

// Release status files that hold no secrets (versions, states, timestamps): the supervisor reads them to confirm which version runs and whether a staged release installed.
const STATUS_FILES = new Set([join("updates", "status.json"), join("updates", "pending.json"), "app-status.json"]);

// Returns a reason string when the path must not be exposed, otherwise null.
/**
 * @param {string} target Absolute path to test.
 * @param {string} home Profile folder the path is relative to.
 * @param {string} root myDot root (under its data folder only inbox and workspaces are readable; copilot and listening stay blocked).
 * @returns {string|null} Reason it is blocked, or null.
 */
export function blockedReason(target, home, root) {
  const rel = relative(home, target);
  const segments = rel.split(sep).filter(Boolean);
  const lower = segments.map(s => s.toLowerCase());
  if (lower.some(s => blockedDirectories.has(s))) return "secret or credential location";
  // .copilot holds tokens and sessions; only its instructions folder (markdown/text) is readable.
  const copilot = lower.indexOf(".copilot");
  if (copilot >= 0) {
    const inside = lower.slice(copilot + 1);
    if (inside.length && (inside[0] !== "instructions" || (inside.length > 1 && !/\.(?:md|mdx|txt)$/.test(inside.at(-1)) && segments.at(-1).includes("."))))
      return "secret or credential location";
  }
  if (segments.length && blockedFiles.test(segments.at(-1))) return "secret or credential file";
  const data = relative(join(root, "data", "copilot"), target);
  if (!data.startsWith("..") && !isAbsolute(data)) return "myDot credential and session store";
  // Encrypted listening logs, their key and diagnostic audio are reachable only through the listening_* tools.
  const listening = relative(join(root, "data", "listening"), target);
  if (!listening.startsWith("..") && !isAbsolute(listening)) return "private listening store (use listening_read)";
  const inData = relative(join(root, "data"), target);
  if (STATUS_FILES.has(inData.toLowerCase())) return null;
  if (inData && !inData.startsWith("..") && !isAbsolute(inData) && !READABLE_DATA.has(inData.split(sep)[0].toLowerCase())) return "myDot private data";
  return null;
}

/**
 * Resolves a user path (relative to `home`) to a real path, requiring it to lie under home, data\inbox, data\workspaces or `extra`
 * (checked before and after symlink resolution) and not be blocked.
 * @returns {{ok: true, path: string}|{ok: false, error: object}} Codes: invalid-path, out-of-scope, not-found, unreadable, blocked.
 */
function resolveScoped(input, home, root, extra = []) {
  if (typeof input !== "string" || !input.trim() || input.includes("\0")) return fail("invalid-path", "A nonempty path is required.");
  const requested = resolve(home, input);
  // The profile folder plus myDot's own inbox and worker workspaces (which may live outside the profile).
  const bases = [home, join(root, "data", "inbox"),   join(root, "data", "workspaces"), ...extra];
  const within = (base, p) => { const r = relative(resolve(base), p); return r === "" || (!r.startsWith("..") && !isAbsolute(r)); };
  if (!bases.some(base => within(base, requested))) return fail("out-of-scope", `Only paths under ${home}, the myDot inbox and worker workspaces may be read.`);
  let real;
  try { real = realpathSync(requested); }
  catch (error) { return fail(error.code === "ENOENT" ? "not-found" : "unreadable", `Cannot resolve path: ${error.code ?? error.message}`); }
  let realHome;
  try { realHome = realpathSync(home); } catch { return fail("unreadable", "Home scope is unavailable."); }
  const realBases = [realHome];
  for (const base of bases.slice(1)) try { realBases.push(realpathSync(base)); } catch { /* not created yet */ }
  if (!realBases.some(base => within(base, real))) return fail("out-of-scope", `Only paths under ${home}, the myDot inbox and worker workspaces may be read.`);
  const reason = blockedReason(requested, home, root) ?? blockedReason(real, realHome, root);
  if (reason) return fail("blocked", `Access denied: ${reason}.`);
  return { ok: true, path: real };
}

// Reads one chunk (default 16KB, max 20KB) so results stay below the host's tool-output cap.
// Follow nextOffset until eof is true to read an entire file.
/**
 * @param {string} input Path (relative to `home` or absolute within scope).
 * @param {string} home Profile folder.
 * @param {string} root myDot root.
 * @param {number} [offset] Byte offset to start at.
 * @param {number} [length] Bytes wanted (1 to 20 KB).
 * @param {string[]} [extra] Additional allowed base folders.
 * @returns {object} On success {ok, path, bytes, offset, length, eof, truncated, nextOffset, content, note?}; otherwise a structured error
 *   (not-a-file, bad-offset, binary, unreadable and the resolveScoped codes). Chunks never end mid UTF-8 character.
 */
export function readTextFile(input, home, root, offset = 0, length = READ_CHUNK, extra = []) {
  const scoped = resolveScoped(input, home, root, extra);
  if (!scoped.ok) return scoped;
  const start = Number.isFinite(Number(offset)) ? Math.max(0, Math.floor(Number(offset))) : 0;
  const want = Math.min(READ_CHUNK_MAX, Math.max(1, Number.isFinite(Number(length)) ? Math.floor(Number(length)) : READ_CHUNK));
  try {
    const info = statSync(scoped.path);
    if (!info.isFile()) return fail("not-a-file", "The path is not a file.");
    if (start > info.size) return fail("bad-offset", `Offset ${start} is beyond the end of the file (${info.size} bytes).`);
    const buffer = Buffer.alloc(Math.min(want, info.size - start));
    const fd = openSync(scoped.path, "r");
    let read;
    try { read = readSync(fd, buffer, 0, buffer.length, start); } finally { closeSync(fd); }
    let chunk = buffer.subarray(0, read);
    if (chunk.includes(0)) return fail("binary", "The file appears to be binary, not UTF-8 text.");
    if (start + chunk.length < info.size) {
      const whole = completeUtf8Length(chunk);
      if (whole > 0) chunk = chunk.subarray(0, whole);
    }
    const next = start + chunk.length;
    const eof = next >= info.size;
    return {
      ok: true, path: scoped.path, bytes: info.size, offset: start, length: chunk.length,
      eof, truncated: !eof, nextOffset: eof ? null : next,
      ...(eof ? {} : { note: `Partial: call read_file again with offset ${next} to continue until eof is true.` }),
      content: chunk.toString("utf8")
    };
  } catch (error) {
    return fail("unreadable", `Cannot read file: ${error.code ?? error.message}`);
  }
}

// Drops a trailing partial UTF-8 sequence so a chunk boundary never splits a character.
function completeUtf8Length(buffer) {
  let i = buffer.length - 1;
  let back = 0;
  while (i >= 0 && back < 4 && (buffer[i] & 0xc0) === 0x80) { i--; back++; }
  if (i < 0) return buffer.length;
  const lead = buffer[i];
  const need = lead >= 0xf0 ? 4 : lead >= 0xe0 ? 3 : lead >= 0xc0 ? 2 : 1;
  return back + 1 < need ? i : buffer.length;
}

/**
 * Lists a directory in scope, name-sorted, omitting blocked entries and capping at LIST_LIMIT.
 * @param {string} input Directory path.
 * @param {string} home Profile folder.
 * @param {string} root myDot root.
 * @param {string[]} [extra] Additional allowed base folders.
 * @returns {object} {ok, path, entries: [{name, type, size?}], total, truncated} or a structured error.
 */
export function listDirectory(input, home, root, extra = []) {
  const scoped = resolveScoped(input, home, root, extra);
  if (!scoped.ok) return scoped;
  try {
    if (!statSync(scoped.path).isDirectory()) return fail("not-a-directory", "The path is not a directory.");
    const entries = [];
    let total = 0;
    for (const entry of readdirSync(scoped.path, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
      const child = join(scoped.path, entry.name);
      if (blockedReason(child, realpathSync(home), root)) continue;
      total++;
      if (entries.length < LIST_LIMIT) {
        let size;
        if (entry.isFile()) try { size = statSync(child).size; } catch { /* unreadable entry */ }
        entries.push({ name: entry.name, type: entry.isDirectory() ? "directory" : entry.isFile() ? "file" : "other", size });
      }
    }
    return { ok: true, path: scoped.path, entries, total, truncated: total > LIST_LIMIT };
  } catch (error) {
    return fail("unreadable", `Cannot list directory: ${error.code ?? error.message}`);
  }
}

/**
 * Reads worker-settings.json from the data folder, falling back to defaults on a missing or invalid file.
 * @param {string} data Data directory.
 * @returns {{allowAll: boolean, stallSeconds: number, warmIdleMinutes: number, maxWarm: number, maxLive: number}}
 */
export function loadWorkerSettings(data) {
  const path = join(data, "worker-settings.json");
  try {
    if (existsSync(path)) {
      const saved = JSON.parse(readFileSync(path, "utf8"));
      return { allowAll: saved.allowAll !== false, stallSeconds: stallSeconds(saved.stallSeconds), ...lifecycleSettings(saved) };
    }
  } catch { /* fall back to the default */ }
  return { allowAll: true, stallSeconds: stallSeconds(), ...lifecycleSettings() };
}

/** @param {unknown} value Seconds. @returns {number} Integer clamped to 30-86400; 300 when not numeric. */
export function stallSeconds(value) {
  const n = Number(value);
  return Number.isFinite(n) ? Math.min(86400, Math.max(30, Math.floor(n))) : 300;
}

/**
 * Merges `settings` over the currently saved worker settings, normalizes them and writes worker-settings.json atomically.
 * @param {string} data Data directory.
 * @param {object} settings Partial settings (allowAll, stallSeconds, warmIdleMinutes, maxWarm, maxLive).
 * @returns {void}
 */
export function saveWorkerSettings(data, settings) {
  const current = loadWorkerSettings(data);
  atomicJson(join(data, "worker-settings.json"), {
    allowAll: (settings.allowAll ?? current.allowAll) !== false,
    stallSeconds: stallSeconds(settings.stallSeconds ?? current.stallSeconds),
    ...lifecycleSettings({ ...current, ...settings })
  });
}
