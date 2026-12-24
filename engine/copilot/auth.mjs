import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";

export const DEFAULT_PINNED_LOGIN = "jhusband_microsoft";
const LOGIN = /^[A-Za-z0-9][A-Za-z0-9_-]{0,38}$/;
// Variables the Copilot CLI or gh would use to pick a credential on their own; the pinned token must win.
const AMBIENT_TOKEN_VARIABLES = /^(GH_TOKEN|GITHUB_TOKEN|GH_ENTERPRISE_TOKEN|GITHUB_ENTERPRISE_TOKEN|COPILOT_GITHUB_TOKEN)$/i;

export function authSettingsPath(data) { return join(data, "copilot-auth.json"); }

// data\copilot-auth.json: {"pinnedLogin":"<github login>"}. Never holds a token.
export function loadPinnedLogin(data) {
  try {
    const path = authSettingsPath(data);
    if (!existsSync(path)) return DEFAULT_PINNED_LOGIN;
    const value = JSON.parse(readFileSync(path, "utf8"))?.pinnedLogin;
    return typeof value === "string" && LOGIN.test(value.trim()) ? value.trim() : DEFAULT_PINNED_LOGIN;
  } catch { return DEFAULT_PINNED_LOGIN; }
}

export function sanitizedEnvironment(environment) {
  const copy = { ...environment };
  for (const name of Object.keys(copy)) if (AMBIENT_TOKEN_VARIABLES.test(name)) delete copy[name];
  return copy;
}

// Asks gh for the token of one named account (works whichever account is active). `run` is injectable for tests.
// Returns {ok:true, token, login} or {ok:false, code, message}; the message never contains a token.
export function resolvePinnedToken(login, run = defaultRun, environment = process.env) {
  if (typeof login !== "string" || !LOGIN.test(login))
    return { ok: false, code: "invalid-login", login, message: `The pinned GitHub login "${String(login).slice(0, 60)}" is not a valid GitHub user name.` };
  // gh ignores --user when GH_TOKEN/GITHUB_TOKEN is set, so ambient tokens are removed from the lookup.
  const env = sanitizedEnvironment(environment);
  try {
    const token = String(run(["auth", "token", "--hostname", "github.com", "--user", login], env) ?? "").trim();
    if (!token) return { ok: false, code: "not-signed-in", login, message: notSignedIn(login) };
    return { ok: true, token, login };
  } catch (error) {
    if (error?.code === "ENOENT") return { ok: false, code: "gh-missing", login, message: "The GitHub CLI (gh) is not installed or not on PATH, so the Copilot sign-in for " + login + " cannot be read. Install gh and sign in as " + login + "." };
    const stderr = String(error?.stderr ?? "");
    if (/no oauth token|not logged in|no account|unknown|not found|is not/i.test(stderr) || error?.status === 1)
      return { ok: false, code: "not-signed-in", login, message: notSignedIn(login) };
    return { ok: false, code: "gh-error", login, message: `gh could not return the sign-in for ${login} (exit ${error?.status ?? "unknown"}).` };
  }
}

const notSignedIn = login => `GitHub account ${login} is not signed in to gh on this computer. myDot's Copilot sign-in is pinned to that account; it needs "gh auth login" completed once as ${login}. The active gh account does not matter.`;

function defaultRun(args, env) {
  return execFileSync("gh", args, { encoding: "utf8", windowsHide: true, env, stdio: ["ignore", "pipe", "pipe"], timeout: 15000 });
}

// After the SDK starts, confirms the session belongs to the pinned login. Returns a status object.
export function checkIdentity(login, auth) {
  const actual = auth?.login ?? auth?.user ?? null;
  if (!auth?.isAuthenticated) return { ok: false, code: "copilot-rejected", login, message: `GitHub Copilot did not accept the sign-in for ${login}. The account needs an active Copilot subscription and a fresh "gh auth login" as ${login}.` };
  if (actual && String(actual).toLowerCase() !== login.toLowerCase())
    return { ok: false, code: "wrong-account", login, message: `Copilot is signed in as ${actual}, not the pinned account ${login}.` };
  return { ok: true, login };
}

// Plain status for app-status.json and the System notice; contains no secrets.
export function authStatus(result, extra = {}) {
  return { pinnedLogin: result.login, ok: result.ok, code: result.ok ? "ok" : result.code, message: result.ok ? `Copilot authentication pinned to ${result.login}.` : result.message, ...extra };
}
