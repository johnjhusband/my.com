// Source checks that apply-update.ps1 and the rollback self-test keep the working-directory safeguards.
import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { join } from "node:path";

const repo = join(import.meta.dirname, "..");
const read = (...parts) => readFileSync(join(repo, ...parts), "utf8");

test("apply-update.ps1 leaves the app directory before the app folder is moved", () => {
  const script = read("runtime", "apply-update.ps1");
  const location = script.search(/^\s*Set-Location\s+-LiteralPath\s+\$Root\s*$/m);
  const current = script.search(/^\s*\[Environment\]::CurrentDirectory\s*=\s*\$Root\s*$/m);
  assert.ok(location >= 0, "Set-Location -LiteralPath $Root is missing from apply-update.ps1");
  assert.ok(current >= 0, "[Environment]::CurrentDirectory = $Root is missing from apply-update.ps1");
  const move = script.search(/\[IO\.Directory\]::Move\(\s*\$app\b/);
  assert.ok(move >= 0, "app folder move not found in apply-update.ps1; update this guard test");
  assert.ok(location < move && current < move, "working-directory reset must come before the app folder is replaced");
});

test("rollback-selftest.ps1 keeps Scenario 9 (inherited working directory)", () => {
  const selftest = read("tests", "rollback-selftest.ps1");
  assert.match(selftest, /Scenario 9: updater inherits the application directory/);
});
