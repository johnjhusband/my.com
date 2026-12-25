// Live integration check: runs the real host against the SDK to verify the supervisor allowlist, worker sessions, connector scoping, source read access and the development-worker staging path.
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { resolve, join } from "node:path";
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from "node:fs";
import assert from "node:assert/strict";

const checks = resolve("data", "checks");
mkdirSync(checks, { recursive: true });
const testRoot = mkdtempSync(join(checks, "integration-"));
writeFileSync(join(testRoot, "SOURCE-PROMPT.md"), "# Fixture project history\nMYDOT_SOURCE_OK:historical-context\n");
const sourceOnly = process.argv.includes("--source-only");
const developmentOnly = process.argv.includes("--development-only");
const sourceRequest = `Dispatch one worker with no connectors to read the COMPLETE file ${join(testRoot, "SOURCE-PROMPT.md")} using ONLY the native view tool with that absolute file path. Do not grep a directory, use shell commands or use other tools. Return the exact MYDOT_SOURCE_OK marker in that file. This is read-only source access validation: no edits, staging, external services or other work.`;
const developmentRequest = `Use update_mydot to dispatch ONE development worker for this harmless isolated validation fixture. The worker must read SOURCE-PROMPT.md and return its exact MYDOT_SOURCE_OK marker, then call stage_mydot_release exactly once WITHOUT editing anything. The fixture intentionally has no .NET SDK, so staging must report that missing prerequisite honestly. Do not download/install anything, modify files, bump versions, use connectors, or touch the real installed app. This request is for validating the development-worker/staging path, not implementing a code change.`;
const child = spawn(process.execPath, [resolve("runtime", "host.mjs"), testRoot], {
  cwd: resolve("."), windowsHide: true, stdio: ["pipe", "pipe", "pipe"]
});
let verified = false;
let dispatched = false;
let isolated = false;
let connectorVerified = false;
let sourceVerified = false;
let developmentVerified = false;
let developmentToolOffered = false;
let phase = developmentOnly ? 3 : sourceOnly ? 2 : 0;
let stderr = "";
let problem;
const timer = setTimeout(() => {
  problem = new Error("Timed out waiting for real supervisor/worker execution.");
  child.stdin.write('{"type":"shutdown"}\n');
  setTimeout(() => child.kill(), 5000).unref();
}, 180000);
child.stderr.on("data", chunk => { stderr = (stderr + chunk).slice(-6000); });
createInterface({ input: child.stdout }).on("line", line => {
  try {
    const event = JSON.parse(line);
    if (event.type === "isolation") {
      assert.deepEqual(event.tools.toSorted(), ["cancel_worker", "close_topic", "dispatch_worker", "keep_alive", "list_directory", "list_harnesses", "list_voices", "listening_delete", "listening_pause", "listening_read", "listening_resume", "listening_status", "message_worker", "read_file", "resume_worker", "set_voice", "set_worker_title", "speak_sample", "task_status", "update_mydot"]);
      isolated = true;
            console.log("Verified live supervisor allowlist: twenty coordination tools only.");
    }
    if (event.type === "ready") {
      child.stdin.write(JSON.stringify({
        type: "submit",
        text: developmentOnly ? developmentRequest : sourceOnly ? sourceRequest : "Delegate one worker to compute 17 times 23 mentally, without using any tools, and return exactly MYDOT_WORKER_OK:391. This is a harmless myDot integration check. Do not write files or use external services beyond Copilot."
      }) + "\n");
    }
    if (event.type === "decision") {
      const { kind, path, resolvedPath, managedApprovalRequired, requestSandboxBypass, tool } = event.details;
      console.log("Permission needs review:", JSON.stringify({ kind, path, resolvedPath, managedApprovalRequired, requestSandboxBypass, tool }));
      child.stdin.write(JSON.stringify({ type: "approve", id: event.id, allow: false }) + "\n");
    }
    if (event.type === "task" && event.task.state === "running") dispatched = true;
    if (event.type === "worker-capabilities" && developmentOnly)
      developmentToolOffered = event.tools.includes("stage_mydot_release");
    if (event.type === "task" && event.task.state === "result-ready") {
      if (phase === 0) {
        assert.match(event.task.result, /MYDOT_WORKER_OK:\s*391/);
        assert.deepEqual(event.task.connectors, []);
        verified = true;
        console.log(`Verified separate worker session ${event.task.sessionId}: MYDOT_WORKER_OK:391`);
      } else if (phase === 1) {
        assert.match(event.task.result, /MYDOT_CONNECTOR_OK/);
        assert.match(event.task.result, /https:\/\/learn\.microsoft\.com/);
        assert.deepEqual(event.task.connectors, ["microsoft-learn"]);
        assert.match(event.task.log, /\[tool\].*(?:microsoft|learn).*(?:search|fetch)/i);
        connectorVerified = true;
        console.log("Verified task-scoped Microsoft Learn connector: real public documentation query.");
      } else if (phase === 2) {
        assert.match(event.task.result, /MYDOT_SOURCE_OK:historical-context/);
        assert.deepEqual(event.task.connectors, []);
        assert.match(event.task.log, /\[tool\].*(?:view|grep|read_file)/i);
        sourceVerified = true;
        console.log("Verified worker read access to the actual fixture source prompt, with no approval bypass or write access.");
      } else {
        assert.equal(event.task.development, true);
        assert.match(event.task.result, /MYDOT_SOURCE_OK:historical-context/);
        assert.match(event.task.result, /maintained project-local \.NET SDK is missing/i);
        assert.match(event.task.log, /\[tool\].*stage_mydot_release/i);
        assert.ok(developmentToolOffered);
        developmentVerified = true;
        console.log("Verified real development-worker routing, historical context and staging-tool invocation; missing SDK fails before installation.");
      }
    }
    if (event.type === "task" && event.task.state === "failed") throw new Error(event.task.error);
    if (event.type === "message") console.log("Supervisor:", event.text);
    if ((verified || sourceOnly || developmentOnly) && event.type === "supervisor-state" && !event.busy) {
      if (phase === 0) {
        phase = 1;
        child.stdin.write(JSON.stringify({
          type: "submit",
          text: "One more harmless integration check: dispatch one worker with only the microsoft-learn connector. Have it call that connector's public Microsoft Docs search for the official RegisterHotKey MOD_NOREPEAT documentation, then return MYDOT_CONNECTOR_OK followed by the official learn.microsoft.com URL. No files, wiki edits, personal/work-data queries, other connectors, interactive sign-in, or business changes."
        }) + "\n");
      } else if (phase === 1 && connectorVerified) {
        phase = 2;
        child.stdin.write(JSON.stringify({
          type: "submit",
          text: sourceRequest
        }) + "\n");
      } else if (sourceVerified || developmentVerified) child.stdin.write('{"type":"shutdown"}\n');
    }
    if (event.type === "fatal" || event.type === "error") throw new Error(event.text);
  } catch (error) {
    problem = error;
    console.error(error.message);
    child.stdin.write('{"type":"shutdown"}\n');
  }
});
const code = await new Promise(resolve => child.on("exit", resolve));
clearTimeout(timer);
rmSync(testRoot, { recursive: true });
assert.ifError(problem);
assert.equal(code, 0, stderr);
assert.ok(isolated && dispatched && (developmentOnly ? developmentVerified : (sourceOnly || (verified && connectorVerified)) && sourceVerified), `Integration incomplete.\n${stderr}`);
console.log(developmentOnly ? "Live development-worker routing, historical context and staging error handling passed."
  : sourceOnly ? "Live supervisor -> worker historical source access passed."
    : "Live supervisor -> isolated workers, result relay, scoped Microsoft connector and historical source access passed.");
