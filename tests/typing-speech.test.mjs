// Source check that typing in the MainForm message box never stops speech.
import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

const source = readFileSync(fileURLToPath(new URL("../MainForm.cs", import.meta.url)), "utf8");

test("typing in the message box never stops speech", () => {
  const start = source.indexOf("request.KeyDown +=");
  const end = source.indexOf("paste.Click +=", start);
  assert.ok(start > 0 && end > start);
  assert.doesNotMatch(source.slice(start, end), /voice\.Stop\(/);
  assert.doesNotMatch(source.match(/request\.TextChanged \+=[^\n]*/)[0], /voice\.Stop\(/);
});

test("speech still stops for the mic, the stop button, Esc and the hotkey", () => {
  assert.match(source, /stopSpeaking\.Click \+= \(_, _\) => voice\.Stop\(\)/);
  assert.match(source, /stopHotkey\.Pressed \+= \(\) => voice\.Stop\(\)/);
  assert.match(source, /StopSpeaking\.IsStopKey\([^\n]*voice\.Speaking\)\s*\{\s*voice\.Stop\(\)/);
  const mic = source.indexOf("Local speech is not ready");
  assert.match(source.slice(mic, mic + 400), /voice\.Stop\(\)/);
});
