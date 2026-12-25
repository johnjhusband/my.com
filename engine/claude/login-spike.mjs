// Login-state spike for the Claude edition. Run by hand: node engine\claude\login-spike.mjs [--sdk]
//
// It answers "is this machine signed in to Claude Code with a subscription?" and never reads, prints or stores a token:
//  1. reports whether API-key style environment variables are present (names only, never values);
//  2. asks the Claude Code CLI itself (`claude auth status`) and prints only a redacted summary;
//  3. with --sdk, makes ONE tiny SDK query (a real network call on your subscription) and prints only the credential
//     source label the SDK reports (apiKeySource) and any error category. It never opens ~/.claude or any credential file.
import { spawnSync } from "node:child_process";

const KEYS = /^(ANTHROPIC_API_KEY|ANTHROPIC_AUTH_TOKEN|CLAUDE_CODE_OAUTH_TOKEN|CLAUDE_CODE_USE_(BEDROCK|VERTEX|FOUNDRY))$/i;
// Truncates to 400 characters and masks token-like strings so nothing credential-shaped is printed.
const redact = text => String(text).replace(/(sk-[A-Za-z0-9_-]{6,}|eyJ[A-Za-z0-9._-]{10,}|[A-Za-z0-9_-]{32,})/g, "[redacted]").slice(0, 400);

const present = Object.keys(process.env).filter(n => KEYS.test(n) && process.env[n]);
console.log(`API-key style variables set: ${present.length ? present.join(", ") + " (remove these; the Claude edition refuses to run with them)" : "none"}`);

const cli = spawnSync("claude", ["auth", "status"], { encoding: "utf8", shell: process.platform === "win32", timeout: 30000 });
if (cli.error || cli.status === null) console.log(`Claude Code CLI: not runnable (${cli.error?.code ?? "timeout"}). Install Claude Code, then run: claude auth login`);
else {
  let summary = redact((cli.stdout || cli.stderr || "").trim());
  try { const parsed = JSON.parse(cli.stdout); summary = `loggedIn=${Boolean(parsed.loggedIn)}${parsed.authMethod ? ` method=${redact(parsed.authMethod)}` : ""}`; } catch { /* plain text */ }
  console.log(`Claude Code CLI exit ${cli.status}: ${summary}`);
}

if (process.argv.includes("--sdk")) {
  try {
    const { query } = await import("@anthropic-ai/claude-agent-sdk");
    const env = { ...process.env }; for (const name of Object.keys(env)) if (KEYS.test(name)) delete env[name];
    const run = query({ prompt: "Reply with the single word ok.", options: { maxTurns: 1, tools: [], settingSources: [], permissionPrompts: "none", persistSession: false, env } });
    for await (const message of run) {
      if (message.type === "system" && message.subtype === "init") console.log(`SDK credential source: ${message.apiKeySource}`);
      if (message.type === "assistant" && message.error) console.log(`SDK error category: ${message.error}`);
      if (message.type === "result") console.log(`SDK result: is_error=${message.is_error} subtype=${message.subtype}`);
    }
  } catch (error) { console.log(`SDK spike failed: ${redact(error?.message ?? error)}`); }
} else console.log("Pass --sdk to also make one real SDK call and print the credential source label.");
