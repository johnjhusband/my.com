/* Reply checker: plain string checks (no model) of the supervisor's final reply text against John's contract rules.
   It only flags; it never rewrites. Rule numbers refer to the shared startup contract. */
import { appendFileSync, mkdirSync } from "node:fs";
import { dirname } from "node:path";

const PRAISE = /\byou(?:'|’)?re (?:absolutely |completely |totally )?right\b|\bgood catch\b|\b(?:great|excellent|good) (?:catch|question|point)\b/i;
const APOLOGY = /\b(?:sorry|apologi[sz]e[sd]?|apologies|my mistake|my bad)\b/i;
const OFFER = /\b(?:let me know|would you like|do you want|shall i|should i|want me to|if you(?:'|’)d like|happy to (?:help|assist))\b/i;

/** @returns {string} The text with fenced code blocks removed. */
function withoutCode(text) { return text.replace(/```[\s\S]*?```/g, "").replace(/```[\s\S]*$/, ""); }

/**
 * Checks one final reply.
 * @param {string} text The supervisor's reply text.
 * @returns {Array<{rule: number, id: string, detail: string}>} Violations; [] when the reply is clean or empty.
 */
export function checkSupervisorReply(text) {
  if (typeof text !== "string" || !text.trim()) return [];
  const out = [];
  const add = (rule, id, detail) => out.push({ rule, id, detail });
  const prose = withoutCode(text);
  const lines = prose.split(/\r?\n/).filter(l => l.trim());
  if (PRAISE.test(prose)) add(7, "praise", "praise phrase");
  if (APOLOGY.test(prose)) add(7, "apology", "apology wording");
  if (/m_ask_user/.test(text)) add(9, "question-card", "mentions the question-card tool");
  const last = (lines.at(-1) ?? "").replace(/^[\s>*_#-]+/, "").replace(/[*_\s]+$/, "");
  if (last.endsWith("?")) add(9, "ends-with-question", "the reply ends with a question");
  else if (OFFER.test(last.split(/(?<=[.!?])\s+/).at(-1) ?? "")) add(9, "ends-with-offer", "the reply ends with an offer");
  const unquoted = lines.filter(l => !/^\s*>/.test(l)).length;
  if (unquoted) add(28, "not-blockquoted", `${unquoted} prose line(s) are not indented with >`);
  if ((prose.match(/\*\*/g) ?? []).length % 2) add(28, "unclosed-bold", "a bold span is not closed");
  if ((text.match(/\*\*COPILOT:\*\*/g) ?? []).length > 1) add(28, "repeated-label", "the COPILOT: label appears more than once");
  return out;
}

/** Appends the rule ids (never the reply text) to a jsonl log. Failures are ignored. */
export function logReplyCheck(path, requestKind, violations) {
  try {
    mkdirSync(dirname(path), { recursive: true });
    appendFileSync(path, JSON.stringify({ at: new Date().toISOString(), kind: requestKind, rules: violations.map(v => v.id) }) + "\n");
  } catch { /* the log is advisory */ }
}

/** @returns {string} A one-line message for the UI. */
export function describeViolations(violations) {
  return `Last reply broke contract rules: ${violations.map(v => `${v.id} (rule ${v.rule})`).join(", ")}.`;
}
