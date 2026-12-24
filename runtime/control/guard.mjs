// Refusals that apply regardless of consent: credentials are typed by the user, and irreversible actions need a fresh yes.

const CREDENTIAL_WORDS = /pass(word|code|phrase)?\b|passwd|\botp\b|one[- ]?time|2fa|mfa|verification code|security code|\bcvv\b|\bcvc\b|card ?number|credit ?card|\bpin\b|secret|api[- ]?key|token|private key/i;
const CREDENTIAL_AUTOCOMPLETE = /current-password|new-password|one-time-code|cc-number|cc-csc|cc-exp/i;

// A field description from the page or the accessibility tree: { type, name, id, label, autocomplete, isPassword, role }.
export function isCredentialField(field = {}) {
  if (field.isPassword === true) return true;
  if (String(field.type ?? "").toLowerCase() === "password") return true;
  if (CREDENTIAL_AUTOCOMPLETE.test(String(field.autocomplete ?? ""))) return true;
  return CREDENTIAL_WORDS.test([field.name, field.id, field.label, field.placeholder].filter(Boolean).join(" "));
}

const IRREVERSIBLE = /\b(send|submit|delete|remove|erase|discard|purchase|buy|pay|order|checkout|place order|confirm|install|uninstall|transfer|publish|post|reply|forward|sign out|log out|unsubscribe|empty|format|reset|overwrite|save and send|share|grant|allow)\b/i;

export function isIrreversibleLabel(label) {
  return IRREVERSIBLE.test(String(label ?? ""));
}

const SENSITIVE_APPS = /^(keepass.*|1password|bitwarden|lastpass|dashlane|credential manager|regedit|cmd|powershell|pwsh|windowsterminal|wt|mmc|taskmgr)$/;
export function isSensitiveApp(name) {
  return SENSITIVE_APPS.test(String(name ?? "").toLowerCase());
}

// Only http(s) pages; plain http only for loopback. Everything else (file:, javascript:, data:, chrome:, edge:) is refused.
export function parseWebUrl(value) {
  let url;
  try { url = new URL(String(value)); } catch { return { ok: false, message: "Not a valid URL." }; }
  const loopback = ["127.0.0.1", "localhost", "[::1]"].includes(url.hostname);
  if (url.protocol === "https:" || (url.protocol === "http:" && loopback)) return { ok: true, url, host: url.hostname.toLowerCase() };
  return { ok: false, message: "Only https pages (or http on this computer) can be opened." };
}
