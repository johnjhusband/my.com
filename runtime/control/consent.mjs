import { randomUUID } from "node:crypto";

// Per-scope, time-boxed, revocable consent for local computer control. Nothing is granted by default, grants live in memory
// only (a restart drops them all), and only the user can create one: the model has no tool that reaches grant().
/** Maximum minutes a single consent grant can last. */
export const MAX_MINUTES = 240;
/** Grant length used when none is given. */
export const DEFAULT_MINUTES = 15;
/** Allowed scope kinds. */
export const KINDS = ["app", "site"];
/** Allowed access modes: "read" (observe) or "act" (also interact). */
export const MODES = ["read", "act"];

/**
 * Canonicalizes a scope target.
 * @param {"app"|"site"} kind Scope kind.
 * @param {string} target An app name (".exe" dropped, no path) or a host name (scheme and path dropped); lowercased.
 * @returns {string} The normalized target.
 * @throws {Error} When the kind or target is invalid.
 */
export function normalizeTarget(kind, target) {
  const text = String(target ?? "").trim().toLowerCase();
  if (kind === "app") {
    const name = text.replace(/\.exe$/, "");
    if (!/^[a-z0-9][a-z0-9 ._-]{0,59}$/.test(name)) throw new Error("An app scope is a plain program name such as notepad (no path, no arguments).");
    return name;
  }
  if (kind === "site") {
    const host = text.replace(/^[a-z]+:\/\//, "").replace(/[/:?#].*$/, "");
    if (!/^[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])?$/.test(host) || host.includes("..")) throw new Error("A site scope is a host name such as example.com or 127.0.0.1.");
    return host;
  }
  throw new Error(`Scope kind must be one of ${KINDS.join(", ")}.`);
}

/** In-memory consent store: grants are per (kind, target), expire, can be revoked, and can all be dropped by kill(). `epoch` increments whenever grants are removed so in-flight work can detect it; `killed` is set by kill() and cleared by the next grant. */
export class ConsentStore {
  #grants = new Map();
  #listeners = new Set();
  #now;
  epoch = 0;
  killed = false;

  /** @param {()=>number} [now] Clock in milliseconds (injectable for tests). */
  constructor(now = Date.now) { this.#now = now; }

  /** @param {(reason:string)=>void} listener Called with "granted", "revoked", "expired" or "killed". @returns {()=>boolean} Unsubscribe function. */
  onChange(listener) { this.#listeners.add(listener); return () => this.#listeners.delete(listener); }
  #changed(reason) { for (const listener of this.#listeners) { try { listener(reason); } catch { /* a listener must not break consent */ } } }

  #expire() {
    const now = this.#now();
    let dropped = false;
    for (const [id, grant] of this.#grants) if (grant.expiresAt <= now) { this.#grants.delete(id); dropped = true; }
    if (dropped) { this.epoch++; this.#changed("expired"); }
  }

  /**
   * Creates a grant, replacing any existing grant for the same kind and target.
   * @param {{kind:"app"|"site", target:string, mode?:"read"|"act", minutes?:number}} grant Minutes are clamped to 1..MAX_MINUTES.
   * @returns {{id:string,kind:string,target:string,mode:string,grantedAt:number,expiresAt:number}} Copy of the new grant.
   * @throws {Error} On an invalid kind, mode or target.
   */
  grant({ kind, target, mode = "read", minutes = DEFAULT_MINUTES }) {
    if (!KINDS.includes(kind)) throw new Error(`Scope kind must be one of ${KINDS.join(", ")}.`);
    if (!MODES.includes(mode)) throw new Error(`Mode must be one of ${MODES.join(", ")}.`);
    const span = Math.min(MAX_MINUTES, Math.max(1, Math.floor(Number(minutes) || DEFAULT_MINUTES)));
    const normalized = normalizeTarget(kind, target);
    for (const [id, existing] of this.#grants) if (existing.kind === kind && existing.target === normalized) this.#grants.delete(id);
    const now = this.#now();
    const grant = { id: randomUUID(), kind, target: normalized, mode, grantedAt: now, expiresAt: now + span * 60000 };
    this.#grants.set(grant.id, grant);
    this.killed = false;
    this.#changed("granted");
    return { ...grant };
  }

  /** @param {string} id Grant id. @returns {boolean} True when a grant was removed. */
  revoke(id) {
    const found = this.#grants.delete(id);
    if (found) { this.epoch++; this.#changed("revoked"); }
    return found;
  }

  // The kill switch: drop every grant at once and invalidate anything in flight.
  kill() {
    this.#grants.clear();
    this.epoch++;
    this.killed = true;
    this.#changed("killed");
  }

  /** @returns {object[]} Copies of the currently active grants (expired ones are dropped first). */
  list() {
    this.#expire();
    return [...this.#grants.values()].map(g => ({ ...g }));
  }

  // need: "read" is satisfied by a read or act grant; "act" only by an act grant.
  /**
   * @param {"app"|"site"} kind Scope kind.
   * @param {string} target Target to check (normalized first).
   * @param {"read"|"act"} [need] Access needed.
   * @returns {{ok:true,grant:object}|{ok:false,code:"bad-scope"|"no-consent"|"read-only",message:string}}
   */
  check(kind, target, need = "read") {
    this.#expire();
    let normalized;
    try { normalized = normalizeTarget(kind, target); } catch (error) { return { ok: false, code: "bad-scope", message: error.message }; }
    const grant = [...this.#grants.values()].find(g => g.kind === kind && g.target === normalized);
    if (!grant) return { ok: false, code: "no-consent", message: `The user has not granted control of ${kind} "${normalized}". Only the user can grant it (Settings > Computer control). Tell them plainly what you need and why.` };
    if (need === "act" && grant.mode !== "act") return { ok: false, code: "read-only", message: `The grant for ${kind} "${normalized}" is read-only; the user must grant act access.` };
    return { ok: true, grant: { ...grant } };
  }

  /** @param {"app"|"site"} kind Scope kind. @returns {boolean} True when any active grant has this kind. */
  hasKind(kind) { return this.list().some(g => g.kind === kind); }
}
