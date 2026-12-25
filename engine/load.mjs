// Dynamic loader that imports engine\<id>\index.mjs and validates it against the engine contract.
import { pathToFileURL } from "node:url";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { assertEngine } from "./contract.mjs";

const here = dirname(fileURLToPath(import.meta.url));

// Engines are imported lazily so the Cortana edition never loads the Anthropic package and vice versa.
/**
 * Imports and instantiates an engine.
 * @param {string} id Engine id (lowercase letters, digits, hyphens).
 * @param {object} context Context passed to the engine module's createEngine.
 * @returns {Promise<object>} The engine, validated by assertEngine.
 * @throws {Error} On an invalid id or a contract violation.
 */
export async function loadEngine(id, context) {
  if (!/^[a-z][a-z0-9-]*$/.test(id ?? "")) throw new Error(`Invalid engine id "${id}".`);
  const module = await import(pathToFileURL(join(here, id, "index.mjs")).href);
  return assertEngine(await module.createEngine(context));
}
