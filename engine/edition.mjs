// Edition (branding/behavior profile) discovery and selection: finds engine\<engine>\edition.json files, picks one,
// and merges it over the legacy Cortana defaults.
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

/** Edition id used when none is selected or the selected id is malformed. */
export const DEFAULT_EDITION = "cortana";

// Values here are the legacy 0.15.7 literals. engine\copilot\edition.json must equal them (asserted in tests), and they
// are what the app uses if that file is unreadable, so a missing file can never change the Cortana edition.
/** Frozen built-in Cortana edition settings, used as the base for every edition and as the fallback profile. */
export const LEGACY_CORTANA = Object.freeze({
  edition: "cortana",
  engine: "copilot",
  appName: "myDot",
  assistantName: "Cortana",
  spokenName: "Court Anna",
  exeName: "myDot",
  dataRoot: "data",
  updateRoot: "data\\updates",
  wake: { names: ["Cortana", "Court Anna", "myDot"], vocabularyPrompt: "Court Anna, what time is it? Hey Cortana. myDot." },
  defaultVoice: null,
  singleInstance: { mutex: "Local\\myDot.Resident", pipePrefix: "myDot.Show" },
  startupRegistryValue: "myDot",
  startMenuName: "myDot",
  connectors: true,
  maxWorkers: 4,
  startListeningPrivate: false,
  model: null
});

const ID = /^[a-z][a-z0-9-]{0,30}$/;

/**
 * Lists the editions declared by engine\*\edition.json under the root. Unreadable or invalid-id files are skipped.
 * @param {string} root Application root directory.
 * @returns {object[]} Parsed edition objects, each with an added `folder` (the engine directory name).
 */
export function listEditions(root) {
  const editions = [];
  const base = join(root, "engine");
  if (!existsSync(base)) return editions;
  for (const entry of readdirSync(base, { withFileTypes: true })) {
    const path = join(base, entry.name, "edition.json");
    if (!entry.isDirectory() || !existsSync(path)) continue;
    try {
      const edition = JSON.parse(readFileSync(path, "utf8"));
      if (ID.test(edition?.edition ?? "")) editions.push({ ...edition, folder: entry.name });
    } catch { /* an unreadable edition file is skipped */ }
  }
  return editions;
}

// Edition selection: explicit id, then MYDOT_EDITION, then <root>\data\edition.txt, then cortana.
/**
 * Resolves the edition id to use.
 * @param {string} root Application root directory.
 * @param {object} [env] Environment (reads MYDOT_EDITION).
 * @param {string} [explicit] Explicit id; wins over env and file.
 * @returns {string} A lowercase valid id, or DEFAULT_EDITION when the candidate is malformed.
 */
export function selectedEditionId(root, env = process.env, explicit) {
  const fromFile = () => {
    try { return readFileSync(join(root, "data", "edition.txt"), "utf8").trim().toLowerCase(); } catch { return ""; }
  };
  const id = String(explicit || env.MYDOT_EDITION || fromFile() || DEFAULT_EDITION).trim().toLowerCase();
  return ID.test(id) ? id : DEFAULT_EDITION;
}

/**
 * Loads the selected edition merged over LEGACY_CORTANA (wake and singleInstance are merged field-wise).
 * MYDOT_ENGINE, when valid, overrides the engine id (used by tests).
 * @param {string} root Application root directory.
 * @param {object} [env] Environment.
 * @param {string} [explicit] Explicit edition id.
 * @returns {object} The edition settings.
 * @throws {Error} When a non-default edition id is not declared by any edition.json.
 */
export function loadEdition(root, env = process.env, explicit) {
  const id = selectedEditionId(root, env, explicit);
  const found = listEditions(root).find(e => e.edition === id);
  if (!found && id !== DEFAULT_EDITION)
    throw new Error(`Unknown edition "${id}": no engine\\<engine>\\edition.json declares it.`);
  const edition = found
    ? { ...LEGACY_CORTANA, ...found, wake: { ...LEGACY_CORTANA.wake, ...found.wake }, singleInstance: { ...LEGACY_CORTANA.singleInstance, ...found.singleInstance } }
    : { ...LEGACY_CORTANA };
  // Tests may swap the engine (MYDOT_ENGINE=fake); an edition never does.
  if (env.MYDOT_ENGINE && /^[a-z][a-z0-9-]*$/.test(env.MYDOT_ENGINE)) edition.engine = env.MYDOT_ENGINE;
  return edition;
}
