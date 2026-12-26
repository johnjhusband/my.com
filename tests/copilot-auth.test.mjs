// Tests Copilot pinned-account auth: default and configured login, token resolution through gh, error messages, environment stripping and no token on disk.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, readFileSync, rmSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createEngine } from "../engine/copilot/index.mjs";
import { DEFAULT_PINNED_LOGIN, loadPinnedLogin, migratePinnedLogin, chooseAccount, resolvePinnedToken, sanitizedEnvironment, checkIdentity, authStatus, authSettingsPath } from "../engine/copilot/auth.mjs";

// Synthetic gh: accounts and tokens are fake; the active account must not matter.
const fakeGh = (accounts, active) => (args, env) => {
  assert.deepEqual(args.slice(0, 5), ["auth", "token", "--hostname", "github.com", "--user"]);
  assert.equal(env.GH_TOKEN, undefined, "ambient GH_TOKEN must not reach gh");
  const login = args[5];
  void active;
  if (!(login in accounts)) { const e = new Error("failed"); e.status = 1; e.stderr = `no oauth token found for github.com account ${login}`; throw e; }
  return accounts[login] + "\n";
};

test("no login is pinned by default and the pin is a setting", () => {
  const dir = mkdtempSync(join(tmpdir(), "auth-"));
  try {
    assert.equal(loadPinnedLogin(dir), DEFAULT_PINNED_LOGIN);
    assert.equal(DEFAULT_PINNED_LOGIN, "");
    writeFileSync(authSettingsPath(dir), JSON.stringify({ pinnedLogin: "other-user" }));
    assert.equal(loadPinnedLogin(dir), "other-user");
    writeFileSync(authSettingsPath(dir), JSON.stringify({ pinnedLogin: "bad login; calc" }));
    assert.equal(loadPinnedLogin(dir), DEFAULT_PINNED_LOGIN);
    writeFileSync(authSettingsPath(dir), "{broken");
    assert.equal(loadPinnedLogin(dir), DEFAULT_PINNED_LOGIN);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("pinned token resolves regardless of which gh account is active", () => {
  const accounts = { "octo-work": "fake-token-work", "octo-personal": "fake-token-personal" };
  for (const active of ["octo-personal", "octo-work"]) {
    const result = resolvePinnedToken("octo-work", fakeGh(accounts, active), { GH_TOKEN: "fake-ambient", PATH: "x" });
    assert.equal(result.ok, true);
    assert.equal(result.token, "fake-token-work");
  }
});

test("missing pinned account, missing gh and bad logins give plain messages without tokens", () => {
  const missing = resolvePinnedToken("octo-work", fakeGh({ "octo-personal": "fake-token-personal" }, "octo-personal"), {});
  assert.equal(missing.ok, false);
  assert.equal(missing.code, "not-signed-in");
  assert.match(missing.message, /octo-work is not signed in/);
  assert.doesNotMatch(JSON.stringify(missing), /fake-token/);
  const noGh = resolvePinnedToken("octo-work", () => { const e = new Error("spawn"); e.code = "ENOENT"; throw e; }, {});
  assert.equal(noGh.code, "gh-missing");
  assert.equal(resolvePinnedToken("a b", () => "x", {}).code, "invalid-login");
  assert.equal(resolvePinnedToken("octo-work", () => "  \n", {}).code, "not-signed-in");
});

test("ambient token variables are stripped and status carries no token", () => {
  const env = sanitizedEnvironment({ GH_TOKEN: "a", github_token: "b", COPILOT_GITHUB_TOKEN: "c", PATH: "p" });
  assert.deepEqual(env, { PATH: "p" });
  assert.equal(checkIdentity("octo-work", { isAuthenticated: true, login: "octo-personal" }).code, "wrong-account");
  assert.equal(checkIdentity("octo-work", { isAuthenticated: false }).code, "copilot-rejected");
  const ok = checkIdentity("octo-work", { isAuthenticated: true, login: "Octo-Work" });
  assert.equal(ok.ok, true);
  assert.equal(authStatus(ok).code, "ok");
});

test("host never writes the token anywhere", () => {
  const source = readFileSync(new URL("../engine/copilot/index.mjs", import.meta.url), "utf8");
  assert.match(source, /resolvePinnedToken/);
  assert.doesNotMatch(source, /auth", "token"/);
});

const statusText = (...logins) => logins.map((l, i) => `github.com\n  ✓ Logged in to github.com account ${l} (keyring)\n  - Active account: ${i === 0 ? "true" : "false"}\n`).join("");

test("upgrade path: a missing pin file is migrated to the only or the sole managed account, never overwritten", () => {
  const dir = mkdtempSync(join(tmpdir(), "auth-"));
  try {
    assert.deepEqual(migratePinnedLogin(dir, () => statusText("octo-personal", "octo_corp")), { migrated: true, login: "octo_corp" });
    assert.equal(loadPinnedLogin(dir), "octo_corp");
    assert.deepEqual(migratePinnedLogin(dir, () => statusText("someone-else")), { migrated: false });
    assert.equal(loadPinnedLogin(dir), "octo_corp");
    rmSync(authSettingsPath(dir));
    assert.equal(migratePinnedLogin(dir, () => statusText("solo")).login, "solo");
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("migration writes nothing when the account is ambiguous, absent or gh is unavailable", () => {
  const dir = mkdtempSync(join(tmpdir(), "auth-"));
  try {
    for (const text of [statusText("a-one", "b-two"), statusText("a_one", "b_two"), "", "You are not logged in"]) {
      assert.equal(migratePinnedLogin(dir, () => text).migrated, false);
      assert.equal(existsSync(authSettingsPath(dir)), false);
    }
    assert.equal(chooseAccount([]), null);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("an empty or invalid pin file is not pinned, and start() reports a plain error instead of using the active account", async () => {
  const dir = mkdtempSync(join(tmpdir(), "auth-"));
  try {
    writeFileSync(authSettingsPath(dir), JSON.stringify({ pinnedLogin: "" }));
    let started = false;
    class FakeClient { async start() { started = true; } async getAuthStatus() { return { isAuthenticated: true, login: "octo-personal" }; } }
    const engine = createEngine({ root: dir, data: dir, home: dir, env: {}, ClientClass: FakeClient, ghStatus: () => statusText("a-one", "b-two") });
    const status = await engine.start();
    assert.equal(status.ok, false);
    assert.equal(status.code, "no-account");
    assert.match(status.message, /Open Settings/);
    assert.equal(started, false, "no SDK sign-in may start without a chosen account");
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test("an install without the pin file keeps its account through createEngine", async () => {
  const dir = mkdtempSync(join(tmpdir(), "auth-"));
  try {
    class FakeClient { async start() {} async getAuthStatus() { return { isAuthenticated: true, login: "octo_corp" }; } }
    const engine = createEngine({ root: dir, data: dir, home: dir, env: {}, ClientClass: FakeClient, ghStatus: () => statusText("octo-personal", "octo_corp") });
    assert.equal(loadPinnedLogin(dir), "octo_corp");
    assert.equal(engine.manifest.id, "copilot");
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
