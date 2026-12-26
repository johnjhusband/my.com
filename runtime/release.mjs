/* Release staging: validates the checkout (syntax checks, tests, .NET build, self-test) and writes a staged update manifest under data\updates. */
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { existsSync, readFileSync, readdirSync, mkdirSync, rmSync } from "node:fs";
import { join, relative } from "node:path";
import { createHash, randomUUID } from "node:crypto";
import { atomicJson } from "./continuity.mjs";
import { runLaunchProof } from "./launch-proof.mjs";

const execute = promisify(execFile);

/**
 * Builds and validates a release into data\updates\stage-<uuid> and writes data\updates\pending.json (state "staged", with per-file SHA-256).
 * Steps: version match between package.json and MyDot.csproj, blocked-version check, `node --check` of runtime files, tests, dotnet restore/publish, and the
 * published app's --self-test, then a hidden launch proof with the real Copilot engine that must see the supervisor model answer (`prove` is injectable for tests). On any failure the stage directory is removed and the error rethrown; installation is not done here.
 * @param {string} root Project root.
 * @param {(label: string) => void} progress Called with a status label per step.
 * @param {{signal?: AbortSignal, taskId?: string, prove?: Function}} [options] Abort signal, the task that requested staging and the launch-proof function.
 * @returns {Promise<{manifest: string, version: string, stage: string}>} Manifest path, version and stage directory.
 * @throws {Error} When the SDK is missing, a staged update already exists, versions mismatch or are blocked, or any step fails.
 */
export async function stageRelease(root, progress, { signal, taskId, prove = runLaunchProof } = {}) {
  signal?.throwIfAborted();
  const sdk = join(root, ".tools", "dotnet", "dotnet.exe");
  if (!existsSync(sdk)) throw new Error("The maintained project-local .NET SDK is missing.");
  const updates = join(root, "data", "updates");
  const stage = join(updates, `stage-${randomUUID()}`);
  const manifest = join(updates, "pending.json");
  if (existsSync(manifest)) throw new Error("A staged update already exists. Finish or resolve it before staging another.");
  mkdirSync(stage, { recursive: true });
  const run = async (executable, args, label) => {
    progress(label);
    try {
      await execute(executable, args, {
        cwd: root, windowsHide: true, timeout: 600000, maxBuffer: 8 * 1024 * 1024, signal,
        env: { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: "1", DOTNET_GENERATE_ASPNET_CERTIFICATE: "false" }
      });
    } catch (error) {
      throw new Error(`${label} failed: ${String(error.stderr || error.stdout || error.message).slice(-6000)}`);
    }
  };
  try {
    const version = JSON.parse(readFileSync(join(root, "package.json"), "utf8")).version;
    const projectVersion = readFileSync(join(root, "MyDot.csproj"), "utf8").match(/<Version>([^<]+)<\/Version>/)?.[1];
    if (version !== projectVersion) throw new Error("C# and package release versions do not match.");
    const blocked = (() => { try { return JSON.parse(readFileSync(join(updates, "blocked-versions.json"), "utf8")).versions ?? []; } catch { return []; } })();
    if (blocked.some(entry => entry.version === version))
      throw new Error(`Version ${version} was rolled back earlier and is blocked. Increase the version number before staging again.`);
    for (const file of readdirSync(join(root, "runtime")).filter(f => f.endsWith(".mjs")))
      await run(process.execPath, ["--check", join("runtime", file)], `Checking ${file}`);
    for (const file of readdirSync(join(root, "runtime", "control")).filter(f => f.endsWith(".mjs")))
      await run(process.execPath, ["--check", join("runtime", "control", file)], `Checking control/${file}`);
    const tests = readdirSync(join(root, "tests")).filter(f => f.endsWith(".test.mjs")).map(f => join("tests", f));
    await run(process.execPath, ["--test", ...tests], "Running coordinator tests");
    await run(sdk, ["restore", "MyDot.csproj", "--source", "https://www.nuget.org/api/v2/", "--ignore-failed-sources", "--nologo", "--verbosity", "minimal"], "Restoring cached build dependencies");
    await run(sdk, ["publish", "MyDot.csproj", "-c", "Release", "--no-restore", "--self-contained", "false",
      "--output", stage, "--nologo", "--verbosity", "minimal", "-p:UseSharedCompilation=false"], "Building staged Windows release");
    await run(join(stage, "myDot.exe"), ["--self-test", "--root", root], "Running Windows regression checks");
    const report = JSON.parse(readFileSync(join(root, "data", "self-test.json"), "utf8"));
    if (!report.passed || report.microphoneOpened !== false) throw new Error("Windows regression report did not pass.");
    // The build must reach its real supervisor model before it can be staged (not the scripted engine).
    await prove(root, stage, version, progress, { signal });
    const files = [];
    function inspect(directory) {
      for (const entry of readdirSync(directory, { withFileTypes: true })) {
        const path = join(directory, entry.name);
        if (entry.isDirectory()) inspect(path);
        else files.push({ path: relative(stage, path), sha256: createHash("sha256").update(readFileSync(path)).digest("hex") });
      }
    }
    inspect(stage);
    signal?.throwIfAborted();
    atomicJson(manifest, { root, stage, version, files, taskId, created: new Date().toISOString(), state: "staged" });
    progress(`Release ${version} validated. Waiting for the supervisor and other workers to become idle.`);
    return { manifest, version, stage };
  } catch (error) {
    rmSync(stage, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    throw error;
  }
}
