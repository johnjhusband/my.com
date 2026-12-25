// Selects which Microsoft MCP connectors a Copilot worker may use and builds the worker profile from the user's Copilot config.
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { homedir } from "node:os";

// Microsoft connector (MCP server) selection for Copilot workers. Only these registered servers, over https on
// Microsoft hosts, are ever handed to a worker.
/** Names of the connectors a Copilot worker may be offered. @type {string[]} */
export const CONNECTOR_NAMES = ["workiq", "OneAsk-CRM", "fabric-iq", "powerbi-remote", "microsoft-learn", "mrc-mcp"];
const serverNames = new Set(CONNECTOR_NAMES);
const microsoftHost = host => ["microsoft.com", "cloud.microsoft", "dynamics.com"].some(domain => host === domain || host.endsWith("." + domain));

/**
 * Filters an MCP configuration down to eligible connectors: allow-listed name, not disabled, http/sse type, https URL
 * without credentials on a Microsoft host. Only the needed fields (tools, X-Variants header, auth redirectPort, OAuth client fields) are copied.
 * @param {{mcpServers?:object}} configuration Parsed mcp-config.json.
 * @returns {Object<string,object>} Eligible servers keyed by name.
 */
export function selectMicrosoftServers(configuration) {
  const servers = {};
  for (const [name, server] of Object.entries(configuration.mcpServers ?? {})) {
    if (!server || typeof server !== "object") continue;
    if (!serverNames.has(name) || server.disabled || !["http", "sse"].includes(server.type)) continue;
    let url;
    try { url = new URL(server.url); } catch { continue; }
    if (url.protocol !== "https:" || url.username || url.password || !microsoftHost(url.hostname)) continue;
    servers[name] = { type: server.type, url: server.url, tools: server.tools ?? ["*"] };
    if (server.headers?.["X-Variants"])
      servers[name].headers = { "X-Variants": server.headers["X-Variants"] };
    if (Number.isInteger(server.auth?.redirectPort)) servers[name].auth = { redirectPort: server.auth.redirectPort };
    for (const field of ["oauthClientId", "oauthPublicClient"])
      if (server[field] !== undefined) servers[name][field] = server[field];
  }
  return servers;
}

/**
 * Builds the MCP server and skill settings for a worker session from <home>\.copilot.
 * @param {string[]|null} [requested] null = all eligible connectors; an array = exactly those; [] = none.
 * @param {string} [home] Home directory.
 * @returns {{mcpServers:object, skillDirectories:string[]}}
 * @throws {Error} When a requested connector is not registered or eligible.
 */
export function workerProfile(requested = null, home = homedir()) {
  const directory = join(home, ".copilot");
  const path = join(directory, "mcp-config.json");
  let mcpServers = requested?.length === 0 ? {} : existsSync(path)
    ? selectMicrosoftServers(JSON.parse(readFileSync(path, "utf8")))
    : {};
  if (requested !== null) {
    if (!Array.isArray(requested) || requested.some(name => !Object.hasOwn(mcpServers, name)))
      throw new Error("A requested Microsoft connector is not registered or eligible.");
    mcpServers = Object.fromEntries(requested.map(name => [name, mcpServers[name]]));
  }
  const skills = join(directory, "skills");
  return { mcpServers, skillDirectories: existsSync(skills) ? [skills] : [] };
}
