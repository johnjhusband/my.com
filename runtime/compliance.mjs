import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

// Host-side check of supervisor replies against the standing rules in core.mjs. It only flags: the reply text is never
// changed or withheld, and the log stores rule names and ids, not reply text.
const IMPERATIVE_TO_USER = /(?:^|[.!?]\s+|\n\s*)(?:please\s+)?(?:say|tell me|try|let me know|go ahead and|you can|you could|you should|you may want to|feel free to|just say|click|open|run|check)\b/i;
const OFFER_ENDING = /(?:would you like|do you want|want me to|shall i|should i|let me know|tell me if|if you(?:'d| would) like)[^.!?\n]*[?.!]?\s*$/i;
const APOLOGY = /\b(?:i apologi[sz]e|i'm sorry|i am sorry|sorry about|my apologies)\b/i;
const PRAISE_OR_AGREE = /\b(?:you(?:'re| are) (?:absolutely |totally |completely )?right|great question|good question|excellent (?:question|point)|good catch|great point)\b/i;

const stripCode = text => String(text ?? "").replace(/```[\s\S]*?```/g, " ").replace(/`[^`]*`/g, " ");

export function checkReply(text) {
  const body = stripCode(text).trim();
  if (!body) return [];
  const violations = [];
  if (IMPERATIVE_TO_USER.test(body)) violations.push("instructs-user");
  if (OFFER_ENDING.test(body) || /\?\s*$/.test(body)) violations.push("ends-with-offer-or-request");
  if (APOLOGY.test(body)) violations.push("apology");
  if (PRAISE_OR_AGREE.test(body)) violations.push("praise-or-agreement");
  return violations;
}

export function logCompliance(dataDir, id, violations, now = new Date()) {
  if (!violations.length) return;
  try {
    mkdirSync(dataDir, { recursive: true });
    const file = join(dataDir, "compliance.jsonl");
    appendFileSync(file, JSON.stringify({ t: now.toISOString(), id, violations }) + "\n");
    const lines = readFileSync(file, "utf8").split("\n").filter(Boolean);
    if (lines.length > 1000) writeFileSync(file, lines.slice(-500).join("\n") + "\n");
  } catch { /* logging must never disturb a reply */ }
}

export const complianceFileExists = dataDir => existsSync(join(dataDir, "compliance.jsonl"));
