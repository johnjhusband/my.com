// Copilot sign-in pinning: resolves the token of one named GitHub account through gh and verifies the identity
// Copilot reports. Tokens are never logged or placed in status objects.
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

/** Value used when no valid pinned login is configured: empty means authentication is not pinned. */
export const DEFAULT_PINNED_LOGIN = "";
const LOGIN = /^[A-Za-z0-9][A-Za-z0-9_-]{0,38}$/;
// Variables the Copilot CLI or gh would use to pick a credential on their own; the pinned token must win.
const AMBIENT_TOKEN_VARIABLES = /^(GH_TOKEN|GITHUB_TOKEN|GH_ENTERPRISE_TOKEN|GITHUB_ENTERPRISE_TOKEN|COPILOT_GITHUB_TOKEN)$/i;

/**
 * @param {string} data Data directory.
 * @returns {string} Path of the pinned-login settings file (copilot-auth.json).
 */
export function authSettingsPath(data) { return join(data, "copilot-auth.json"); }

// data\copilot-auth.json: {"pinnedLogin":"<github login>"}. Never holds a token.
/**
 * Reads the pinned GitHub login from the settings file.
 * @param {string} data Data directory.
 * @returns {string} The configured login, or "" (not pinned) when the file is missing, unreadable or invalid.
 */
export function loadPinnedLogin(data) {
  try {
    const path = authSettingsPath(data);
    if (!existsSync(path)) return DEFAULT_PINNED_LOGIN;
    const value = JSON.parse(readFileSync(path, "utf8"))?.pinnedLogin;
    return typeof value === "string" && LOGIN.test(value.trim()) ? value.trim() : DEFAULT_PINNED_LOGIN;
  } catch { return DEFAULT_PINNED_LOGIN; }
}

/**
 * Lists the GitHub logins gh is signed in as on github.com (parsed from `gh auth status`; no tokens are read).
 * @param {(env:object)=>string} [run] Returns the status text (injectable for tests); empty when gh is missing or fails.
 * @param {object} [environment] Environment the lookup starts from (ambient tokens are stripped so every stored account is listed).
 * @returns {string[]} Unique valid logins, in the order gh prints them.
 */
export function listGhAccounts(run = defaultStatusRun, environment = process.env) {
  const text = String(run(sanitizedEnvironment(environment)) ?? "");
  const found = [];
  for (const match of text.matchAll(/Logged in to github\.com account (\S+)/g))
    if (LOGIN.test(match[1]) && !found.includes(match[1])) found.push(match[1]);
  return found;
}

/**
 * Picks the account to pin when the user has not chosen one: the only signed-in account, or, when several are
 * signed in, the single Enterprise Managed account (its login contains "_"). Anything ambiguous returns null.
 * @param {string[]} accounts Signed-in logins.
 * @returns {string|null} The login to pin, or null when there is no unambiguous choice.
 */
export function chooseAccount(accounts) {
  if (accounts.length === 1) return accounts[0];
  const managed = accounts.filter(login => login.includes("_"));
  return managed.length === 1 ? managed[0] : null;
}

/**
 * Upgrade step for installs that have no copilot-auth.json: writes the pin file for the account chosen by chooseAccount,
 * so an existing install keeps signing in as it did before pinning became a setting. Never overwrites an existing file.
 * @param {string} data Data directory.
 * @param {(env:object)=>string} [run] gh status runner (injectable for tests).
 * @returns {{migrated:boolean,login?:string}} The login written, when one was.
 */
export function migratePinnedLogin(data, run = defaultStatusRun) {
  const path = authSettingsPath(data);
  if (existsSync(path)) return { migrated: false };
  const login = chooseAccount(listGhAccounts(run));
  if (!login) return { migrated: false };
  mkdirSync(data, { recursive: true });
  writeFileSync(path, JSON.stringify({ pinnedLogin: login }, null, 2), { flag: "wx" });
  return { migrated: true, login };
}

/**
 * @param {object} environment Environment variables.
 * @returns {object} A copy with ambient GitHub/Copilot token variables removed.
 */
export function sanitizedEnvironment(environment) {
  const copy = { ...environment };
  for (const name of Object.keys(copy)) if (AMBIENT_TOKEN_VARIABLES.test(name)) delete copy[name];
  return copy;
}

// Asks gh for the token of one named account (works whichever account is active). `run` is injectable for tests.
// Returns {ok:true, token, login} or {ok:false, code, message}; the message never contains a token.
/**
 * @param {string} login GitHub login to look up.
 * @param {(args:string[], env:object)=>string} [run] gh runner (injectable for tests).
 * @param {object} [environment] Environment the lookup starts from (ambient tokens are stripped).
 * @returns {{ok:true,token:string,login:string}|{ok:false,code:string,login:string,message:string}} Failure codes: invalid-login, not-signed-in, gh-missing, gh-error.
 */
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

// Runs gh synchronously (15 s timeout, no console window) and returns its stdout; throws on failure.
function defaultRun(args, env) {
  return execFileSync("gh", args, { encoding: "utf8", windowsHide: true, env, stdio: ["ignore", "pipe", "pipe"], timeout: 15000 });
}

// Runs `gh auth status` and returns its text (older gh prints it on stderr); empty when gh is missing or times out.
function defaultStatusRun(env) {
  const result = spawnSync("gh", ["auth", "status", "--hostname", "github.com"], { encoding: "utf8", windowsHide: true, env, timeout: 15000 });
  return `${result.stdout ?? ""}\n${result.stderr ?? ""}`;
}

// After the SDK starts, confirms the session belongs to the pinned login. Returns a status object.
/**
 * @param {string} login The pinned login.
 * @param {{isAuthenticated?:boolean,login?:string,user?:string}} auth Auth status reported by the Copilot SDK.
 * @returns {{ok:boolean,login:string,code?:string,message?:string}} Failure codes: copilot-rejected, wrong-account.
 */
export function checkIdentity(login, auth) {
  const actual = auth?.login ?? auth?.user ?? null;
  if (!auth?.isAuthenticated) return { ok: false, code: "copilot-rejected", login, message: `GitHub Copilot did not accept the sign-in for ${login}. The account needs an active Copilot subscription and a fresh "gh auth login" as ${login}.` };
  if (actual && String(actual).toLowerCase() !== login.toLowerCase())
    return { ok: false, code: "wrong-account", login, message: `Copilot is signed in as ${actual}, not the pinned account ${login}.` };
  return { ok: true, login };
}

// Plain status for app-status.json and the System notice; contains no secrets.
/**
 * @param {{ok:boolean,login:string,code?:string,message?:string}} result Outcome of resolvePinnedToken or checkIdentity.
 * @param {object} [extra] Extra fields merged into the status.
 * @returns {{pinnedLogin:string,ok:boolean,code:string,message:string}} Secret-free status ("ok" code on success).
 */
export function authStatus(result, extra = {}) {
  return { pinnedLogin: result.login, ok: result.ok, code: result.ok ? "ok" : result.code, message: result.ok ? `Copilot authentication pinned to ${result.login}.` : result.message, ...extra };
}
