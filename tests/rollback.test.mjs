// Runs the PowerShell rollback self-test covering the update watchdog and rollback script against synthetic failures.
import test from "node:test";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { join } from "node:path";

test("rollback watchdog and script handle synthetic update failures", { timeout: 240000 }, () => {
  const repo = join(import.meta.dirname, "..");
  let output = "";
  try {
    output = execFileSync("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", join(repo, "tests", "rollback-selftest.ps1"), "-Repo", repo],
      { encoding: "utf8", windowsHide: true, timeout: 220000 });
  } catch (error) {
    assert.fail(`${error.stdout || ""}\n${error.stderr || ""}`);
  }
  assert.match(output, /ROLLBACK SELF-TESTS PASSED/);
});
