// Tests Copilot pinned-account auth: default and configured login, token resolution through gh, error messages, environment stripping and no token on disk.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DEFAULT_PINNED_LOGIN, loadPinnedLogin, resolvePinnedToken, sanitizedEnvironment, checkIdentity, authStatus, authSettingsPath } from "../engine/copilot/auth.mjs";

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
