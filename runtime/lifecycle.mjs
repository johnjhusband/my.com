/* Worker lifecycle policy: pool limits, warm/park planning, turn-boundary tracking and worker-kind lookup. */
// Worker lifecycle: warm (session open, idle) vs parked (disconnected, resumable on disk).
// Pure helpers so the policy can be tested with fake sessions; host.mjs wires them to real SDK sessions.

/** Default pool policy: minutes before an idle warm session parks, max warm sessions, max live (running + warm) sessions. */
export const LIFECYCLE_DEFAULTS = { warmIdleMinutes: 20, maxWarm: 3, maxLive: 6 };
/** Maximum number of workers running at once. */
export const RUNNING_LIMIT = 4;
/** Task state name for a worker whose session is open but idle. */
export const WARM_STATE = "idle-warm";

/** Floors a numeric value and clamps it to [min, max]; returns `fallback` when not finite. */
const whole = (value, fallback, min, max) => {
  const n = Number(value);
  return Number.isFinite(n) ? Math.min(max, Math.max(min, Math.floor(n))) : fallback;
};

/**
 * Normalizes user settings into clamped integers (warmIdleMinutes 1-240, maxWarm 0-6, maxLive max(1,maxWarm)-12), using defaults for invalid values.
 * @param {{warmIdleMinutes?: number, maxWarm?: number, maxLive?: number}} [raw]
 * @returns {{warmIdleMinutes: number, maxWarm: number, maxLive: number}}
 */
export function lifecycleSettings(raw = {}) {
  const maxWarm = whole(raw.maxWarm, LIFECYCLE_DEFAULTS.maxWarm, 0, 6);
  return {
    warmIdleMinutes: whole(raw.warmIdleMinutes, LIFECYCLE_DEFAULTS.warmIdleMinutes, 1, 240),
    maxWarm,
    maxLive: whole(raw.maxLive, LIFECYCLE_DEFAULTS.maxLive, Math.max(1, maxWarm), 12)
  };
}

/** @param {Map<string, {warm?: boolean, lastUsedAt?: number}>} active Live controls by task id. @returns {Array} [id, control] pairs that are warm. */
export const warmControls = active => [...active.entries()].filter(([, control]) => control.warm);
/** @param {Map} active Live controls by task id. @returns {number} Controls that are not warm. */
export const runningCount = active => [...active.values()].filter(control => !control.warm).length;
/** @param {Map} active Live controls by task id. @returns {{live: number, warm: number, running: number}} */
export const poolStats = active => ({ live: active.size, warm: warmControls(active).length, running: runningCount(active) });

const oldestFirst = (a, b) => (a[1].lastUsedAt ?? 0) - (b[1].lastUsedAt ?? 0);

// Which warm sessions (least recently used first) must be parked so that `selfId` can become warm, and whether it may.
// `selfId` is a running control that just finished its turn (so it counts as live but not as warm).
/**
 * @param {Map} active Live controls by task id.
 * @param {string} selfId Task id wanting to become warm.
 * @param {{maxWarm: number, maxLive: number}} settings
 * @returns {{park: string[], ok: boolean}} Ids to park (oldest first) and whether `selfId` may stay warm afterwards.
 */
export function planWarm(active, selfId, settings) {
  const others = warmControls(active).filter(([id]) => id !== selfId).sort(oldestFirst);
  const park = [];
  let warm = others.length, live = active.size;
  while (others.length && (warm >= settings.maxWarm || live > settings.maxLive)) {
    park.push(others.shift()[0]);
    warm--; live--;
  }
  return { park, ok: settings.maxWarm > 0 && warm < settings.maxWarm && live <= settings.maxLive };
}

// Warm sessions to park so a new running worker fits under the live cap; ok=false when running workers alone fill it.
/**
 * @param {Map} active Live controls by task id.
 * @param {{maxLive: number}} settings
 * @returns {{park: string[], ok: boolean}} Warm ids to park (oldest first) and whether a new worker fits.
 */
export function planRoom(active, settings) {
  const warm = warmControls(active).sort(oldestFirst);
  const park = [];
  let live = active.size;
  while (live >= settings.maxLive && warm.length) { park.push(warm.shift()[0]); live--; }
  return { park, ok: live < settings.maxLive };
}

/**
 * Warm sessions idle for at least their allowed time.
 * @param {Map} active Live controls by task id.
 * @param {number} now Current time in ms.
 * @param {{warmIdleMinutes: number}} settings
 * @param {(id: string) => number|undefined} [taskMinutes] Optional per-task idle minutes override (clamped 1-240).
 * @returns {string[]} Ids to park.
 */
export function expiredWarm(active, now, settings, taskMinutes = () => undefined) {
  return warmControls(active).filter(([id, control]) => {
    const minutes = whole(taskMinutes(id), settings.warmIdleMinutes, 1, 240);
    return now - (control.lastUsedAt ?? now) >= minutes * 60000;
  }).map(([id]) => id);
}

// Detects turn boundaries from session events for every turn of a long-lived session (first turn and follow-ups alike).
export class TurnTracker {
  constructor() { this.open = false; this.started = false; this.lastText = ""; }
  /** Starts tracking a new turn, resetting captured text. */
  begin() { this.open = true; this.started = false; this.lastText = ""; }
  /** Stops tracking without producing a result. */
  end() { this.open = false; }
  // Consumes normalized events (engine\contract.mjs): user, assistant {text}, idle {aborted, mode}, error {message}.
  /**
   * Feeds one event. Sub-agent events and events outside an open turn are ignored; autopilot idles and idles before any user/assistant event don't end the turn.
   * @param {{type: string, text?: string, aborted?: boolean, mode?: string, message?: string, agentId?: string}} event
   * @returns {{kind: "done", text: string}|{kind: "error", message: string}|null} Result when the turn ended, else null.
   */
  observe(event) {
    if (!this.open || event?.agentId) return null;
    switch (event.type) {
      case "user": this.started = true; return null;
      case "assistant":
        this.started = true;
        this.lastText = event.text ?? this.lastText;
        return null;
      case "idle":
        if (!this.started || event.mode === "autopilot") return null;
        this.open = false;
        return event.aborted
          ? { kind: "error", message: "The requested run was aborted before completion." }
          : { kind: "done", text: this.lastText };
      case "error":
        this.open = false;
        return { kind: "error", message: event.message ?? "Session error." };
      default: return null;
    }
  }
}

// The seam for other worker kinds. Today only the Copilot SDK session kind exists; a kind provides how to start,
// deliver a message to, and park its workers, and the supervisor tools resolve a task's kind through here.
/**
 * @param {Record<string, object>} kinds Worker-kind implementations by name.
 * @param {string} fallback Kind name used when a task's kind is unknown.
 * @returns {(task: {kind?: string, harness?: string}) => object} Resolver returning the task's kind (by `kind` or `harness`) or the fallback.
 */
export function createKindRegistry(kinds, fallback) {
  return task => kinds[task?.kind ?? task?.harness] ?? kinds[fallback];
}
