import { pathToFileURL } from "node:url";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { assertEngine } from "./contract.mjs";

const here = dirname(fileURLToPath(import.meta.url));

// Engines are imported lazily so the Cortana edition never loads the Anthropic package and vice versa.
export async function loadEngine(id, context) {
  if (!/^[a-z][a-z0-9-]*$/.test(id ?? "")) throw new Error(`Invalid engine id "${id}".`);
  const module = await import(pathToFileURL(join(here, id, "index.mjs")).href);
  return assertEngine(await module.createEngine(context));
}
