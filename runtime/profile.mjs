import { existsSync, readFileSync, realpathSync } from "node:fs";
import { join, relative, isAbsolute } from "node:path";
import { homedir } from "node:os";

const serverNames = new Set(["OneAsk-CRM", "fabric-iq", "microsoft-learn", "mrc-mcp", "powerbi-remote", "workiq"]);
const microsoftHost = host => ["microsoft.com", "cloud.microsoft", "dynamics.com"].some(domain => host === domain || host.endsWith("." + domain));

export function isProjectSourceRead(request, root) {
  const requestedPath = request.resolvedPath ?? request.path;
  if (request.kind !== "read" || request.managedApprovalRequired || request.requestSandboxBypass ||
      typeof requestedPath !== "string" || !isAbsolute(requestedPath)) return false;
  try {
    const path = relative(realpathSync(root), realpathSync(requestedPath));
    return /^(?:[^\\/]+\.cs|MyDot\.csproj|package(?:-lock)?\.json|SOURCE-PROMPT\.md|ThirdPartyNotices\.txt|(?:runtime|tests)[\\/][^\\/]+\.(?:mjs|ps1))$/i.test(path);
  } catch { return false; }
}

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

export function workerProfile(requested = null) {
  const directory = join(homedir(), ".copilot");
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
