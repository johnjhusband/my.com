// Tests the screen_look and screen_windows tools: redacted image delivery, worker targeting and failure handling.
import test from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createScreenTools } from "../runtime/screen.mjs";

const PNG = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==", "base64");

function setup(look) {
  const root = mkdtempSync(join(tmpdir(), "mydot-screen-"));
  mkdirSync(join(root, "data", "inbox", "screens"), { recursive: true });
  const file = join(root, "data", "inbox", "screens", "look.png");
  writeFileSync(file, PNG);
  const sent = [];
  const calls = [];
  const tools = Object.fromEntries(createScreenTools({
    root,
    appCall: async (action, args) => { calls.push([action, args]); return look(action, args, file); },
    resolveWorker: ref => { if (ref === "nope") throw new Error("No such task."); return "task-1"; },
    sendToSupervisor: async (text, attachments) => sent.push({ to: "supervisor", text, attachments }),
    sendToWorker: async (id, text, attachments) => sent.push({ to: id, text, attachments })
  }).map(([name, , , , handler]) => [name, handler]));
  return { root, tools, sent, calls };
}

const result = (file, extra = {}) => ({ path: file, kind: "screen", target: "all screens", width: 1, height: 1, redacted: { email: 2 }, blocked: [], note: "limits", ...extra });

test("screen_look delivers only the redacted image to the supervisor", async () => {
  const { root, tools, sent, calls } = setup((a, args, file) => result(file));
  try {
    const out = await tools.screen_look({ scope: "screen" });
    assert.equal(out.ok, true);
    assert.deepEqual(calls, [["look", { scope: "screen", window: undefined }]]);
    assert.equal(sent.length, 1);
    assert.equal(sent[0].to, "supervisor");
    assert.equal(sent[0].attachments[0].type, "blob");
    assert.equal(sent[0].attachments[0].mimeType, "image/png");
    assert.match(sent[0].text, /email x2/);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("screen_look can target a worker and rejects unknown tasks before capturing", async () => {
  const { root, tools, sent, calls } = setup((a, args, file) => result(file, { kind: "window", target: "Notepad" }));
  try {
    assert.equal((await tools.screen_look({ scope: "window", window: "notepad", task: "t" })).ok, true);
    assert.equal(sent[0].to, "task-1");
    const bad = await tools.screen_look({ scope: "screen", task: "nope" });
    assert.equal(bad.ok, false);
    assert.equal(calls.length, 1);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("screen_look still delivers and passes on the note when the OCR check did not run", async () => {
  const { root, tools, sent } = setup((a, args, file) => result(file, { redacted: { "password-field": 1, "blocked-window": 1 }, blocked: ["app:keepass"], note: "The OCR text check did NOT run (no OCR language)." }));
  try {
    const out = await tools.screen_look({ scope: "screen" });
    assert.equal(out.ok, true);
    assert.match(out.note, /did NOT run/);
    assert.deepEqual(out.blocked, ["app:keepass"]);
    assert.equal(sent.length, 1);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test("screen_look sends nothing when the app fails or returns a file outside the inbox", async () => {
  const failing = setup(() => { throw new Error("Windows would not draw that window."); });
  const outside = setup(() => result(join(tmpdir(), "elsewhere.png")));
  try {
    const f = await failing.tools.screen_look({ scope: "screen" });
    assert.equal(f.ok, false);
    assert.match(f.error.message, /draw that window/);
    assert.equal(failing.sent.length, 0);
    const o = await outside.tools.screen_look({ scope: "screen" });
    assert.equal(o.ok, false);
    assert.equal(outside.sent.length, 0);
  } finally { rmSync(failing.root, { recursive: true, force: true }); rmSync(outside.root, { recursive: true, force: true }); }
});

test("screen_windows passes the window list through", async () => {
  const { root, tools } = setup(() => ({ windows: [{ process: "notepad", title: "a" }] }));
  try {
    const out = await tools.screen_windows({});
    assert.equal(out.ok, true);
    assert.equal(out.windows.length, 1);
  } finally { rmSync(root, { recursive: true, force: true }); }
});
