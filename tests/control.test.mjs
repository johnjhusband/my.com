// Tests local computer control: consent store, guard refusals, controller tools, kill switch, CDP method allow-list and (when Edge exists) a real browser.
import test from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { mkdtempSync, rmSync, readFileSync, existsSync } from "node:fs";
import { join } from "node:path";
import { tmpdir } from "node:os";
import { ConsentStore, normalizeTarget } from "../runtime/control/consent.mjs";
import { isCredentialField, isIrreversibleLabel, parseWebUrl, isSensitiveApp } from "../runtime/control/guard.mjs";
import { createController, loadControlSettings, CONTROL_TOOL_NAMES } from "../runtime/control/controller.mjs";
import { EdgeBrowser, ALLOWED_METHODS, findEdge } from "../runtime/control/cdp.mjs";
import { coordinatorSpec, COORDINATOR_TOOLS } from "../runtime/core.mjs";

const clock = () => { let t = 1_000_000; const fn = () => t; fn.advance = ms => { t += ms; }; return fn; };
const scratch = () => mkdtempSync(join(tmpdir(), "mydot-control-"));

// A scripted stand-in for the page: no browser involved.
function fakeBrowser(pages) {
  const state = { href: "about:blank", target: null, typed: [], clicked: 0, closed: 0, blanked: 0 };
  const browser = {
    state, running: true,
    async navigate(url) { state.href = pages[url]?.redirect ?? url; return { href: state.href, title: "t", ready: "complete" }; },
    async location() { return { href: state.href, title: "t", ready: "complete" }; },
    async describe(selector) { state.target = pages[state.href]?.elements?.[selector]; return state.target ? { found: true, ...state.target } : { found: false }; },
    async click() { state.clicked++; return { ok: true }; },
    async type(text) { state.typed.push(text); return { ok: true }; },
    async read() { return { found: true, href: state.href, title: "t", text: "hello", controls: pages[state.href]?.controls ?? [] }; },
    async blank() { state.href = "about:blank"; state.blanked++; },
    async close() { state.closed++; }
  };
  return browser;
}
function fakeUia() {
  const calls = [];
  const elements = { Save: { name: "Save", controlType: "Button", isPassword: false }, Send: { name: "Send", controlType: "Button", isPassword: false }, Body: { name: "Body", controlType: "Edit", isPassword: false }, Secret: { name: "Secret", controlType: "Edit", isPassword: true } };
  return {
    calls,
    open: async app => { calls.push(["open", app]); return { ok: true, opened: app }; },
    read: async app => { calls.push(["read", app]); return { ok: true, window: "w", elements: [{ name: "Body", controlType: "Edit", value: "text" }, { name: "Password", controlType: "Edit", isPassword: true, value: "hunter2" }] }; },
    describe: async (app, name) => elements[name] ? { ok: true, element: elements[name] } : { ok: false, code: "not-found", message: "none" },
    invoke: async (app, name) => { calls.push(["invoke", app, name]); return { ok: true, via: "invoke" }; },
    type: async (app, name, text) => { calls.push(["type", app, name, text]); return { ok: true }; }
  };
}
const setup = (extra = {}) => {
  const data = scratch();
  const events = [];
  const now = clock();
  const pages = {
    "https://example.com/": { elements: { "#go": { tag: "button", type: "button", label: "Next", signIn: false }, "#send": { tag: "button", type: "button", label: "Send message", signIn: false },
      "#pw": { tag: "input", type: "password", label: "Password", signIn: true, editable: true }, "#q": { tag: "input", type: "text", label: "Search", signIn: false, editable: true } },
      controls: [{ ref: "r0", tag: "input", type: "password", label: "Password" }, { ref: "r1", tag: "a", type: "", label: "Docs", href: "https://example.com/docs" }] },
    "https://example.com/out": { redirect: "https://evil.example.net/" }
  };
  const browser = fakeBrowser(pages);
  const uia = fakeUia();
  const answers = extra.answers ?? [];
  const controller = createController({ data, emit: e => events.push(e), confirm: async text => { events.push({ type: "asked", text }); return answers.shift() ?? false; }, browser, uia, now });
  const tool = name => controller.tools.find(t => t.name === name).handler;
  return { data, events, now, browser, uia, controller, tool, done: () => { controller.shutdown(); rmSync(data, { recursive: true, force: true }); } };
};

test("consent: nothing is granted by default; grants are scoped, time-boxed and revocable", () => {
  const now = clock();
  const store = new ConsentStore(now);
  assert.equal(store.list().length, 0);
  assert.equal(store.check("site", "example.com").code, "no-consent");
  const grant = store.grant({ kind: "site", target: "https://Example.com/path", mode: "read", minutes: 5 });
  assert.equal(grant.target, "example.com");
  assert.equal(store.check("site", "example.com", "read").ok, true);
  assert.equal(store.check("site", "example.com", "act").code, "read-only");
  assert.equal(store.check("site", "other.com").code, "no-consent");
  assert.equal(store.check("app", "example.com").code, "no-consent");
  now.advance(5 * 60000 + 1);
  assert.equal(store.check("site", "example.com").code, "no-consent");
  const again = store.grant({ kind: "app", target: "notepad.exe", mode: "act", minutes: 99999 });
  assert.equal(again.expiresAt - again.grantedAt, 240 * 60000);
  assert.equal(store.revoke(again.id), true);
  assert.equal(store.check("app", "notepad").ok, false);
  assert.throws(() => normalizeTarget("app", "C:\\Windows\\notepad.exe"));
  assert.throws(() => normalizeTarget("site", "exa mple"));
});

test("consent: the kill switch drops every grant at once and bumps the epoch", () => {
  const store = new ConsentStore(clock());
  store.grant({ kind: "site", target: "a.com", mode: "act" });
  store.grant({ kind: "app", target: "notepad", mode: "act" });
  const epoch = store.epoch;
  store.kill();
  assert.equal(store.list().length, 0);
  assert.equal(store.killed, true);
  assert.ok(store.epoch > epoch);
  store.grant({ kind: "site", target: "a.com" });
  assert.equal(store.killed, false);
});

test("guard: credentials, irreversible labels, sensitive apps and unsafe URLs are recognised", () => {
  assert.equal(isCredentialField({ type: "password" }), true);
  assert.equal(isCredentialField({ autocomplete: "one-time-code" }), true);
  assert.equal(isCredentialField({ name: "cardNumber" }), true);
  assert.equal(isCredentialField({ isPassword: true }), true);
  assert.equal(isCredentialField({ type: "text", label: "Search" }), false);
  for (const label of ["Send", "Delete account", "Buy now", "Place order", "Install"]) assert.equal(isIrreversibleLabel(label), true, label);
  assert.equal(isIrreversibleLabel("Next"), false);
  assert.equal(isSensitiveApp("powershell"), true);
  assert.equal(isSensitiveApp("notepad"), false);
  assert.equal(parseWebUrl("https://example.com/a").ok, true);
  assert.equal(parseWebUrl("http://127.0.0.1:8080/").ok, true);
  for (const bad of ["http://example.com/", "file:///C:/x", "javascript:alert(1)", "data:text/html,x", "edge://settings", "nope"]) assert.equal(parseWebUrl(bad).ok, false, bad);
});

test("controller: without a grant every tool refuses and nothing reaches the browser or the app", async () => {
  const s = setup();
  try {
    assert.equal((await s.tool("browser_navigate")({ url: "https://example.com/" })).error.code, "no-consent");
    assert.equal((await s.tool("ui_open_app")({ app: "notepad" })).error.code, "no-consent");
    assert.equal((await s.tool("ui_read")({ app: "notepad" })).error.code, "no-consent");
    assert.equal(s.browser.state.href, "about:blank");
    assert.equal(s.uia.calls.length, 0);
    const status = await s.tool("control_status")({});
    assert.deepEqual(status.grants, []);
    assert.ok(readFileSync(join(s.data, "control", "activity.jsonl"), "utf8").includes("refused (no-consent)"));
  } finally { s.done(); }
});

test("controller: read grant allows reading but not acting; credential fields are blocked in what is returned", async () => {
  const s = setup();
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "read", minutes: 10 });
    assert.equal((await s.tool("browser_navigate")({ url: "https://example.com/" })).ok, true);
    const page = await s.tool("browser_read")({});
    assert.equal(page.ok, true);
    assert.deepEqual(page.controls[0], { ref: "r0", tag: "input", blocked: true });
    assert.equal(page.controls[1].label, "Docs");
    assert.equal((await s.tool("browser_click")({ selector: "#go" })).error.code, "read-only");
    assert.equal(s.browser.state.clicked, 0);
  } finally { s.done(); }
});

test("controller: act grant clicks and types, but never into sign-in or password fields", async () => {
  const s = setup();
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "act" });
    await s.tool("browser_navigate")({ url: "https://example.com/" });
    assert.equal((await s.tool("browser_click")({ selector: "#go" })).ok, true);
    assert.equal((await s.tool("browser_type")({ selector: "#q", text: "my secret search" })).ok, true);
    assert.equal(s.browser.state.typed[0], "my secret search");
    assert.equal((await s.tool("browser_type")({ selector: "#pw", text: "hunter2" })).error.code, "credential");
    assert.equal((await s.tool("browser_click")({ selector: "#pw" })).error.code, "credential");
    assert.equal(s.browser.state.typed.length, 1);
    const log = readFileSync(join(s.data, "control", "activity.jsonl"), "utf8");
    assert.ok(!log.includes("my secret search") && !log.includes("hunter2"), "typed text is never logged");
    assert.match(log, /characters/);
  } finally { s.done(); }
});

test("controller: irreversible actions need a fresh yes from the user each time; the default answer is no", async () => {
  const s = setup({ answers: [true] });
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "act" });
    await s.tool("browser_navigate")({ url: "https://example.com/" });
    assert.equal((await s.tool("browser_click")({ selector: "#send" })).ok, true);
    assert.equal(s.browser.state.clicked, 1);
    const second = await s.tool("browser_click")({ selector: "#send" });
    assert.equal(second.error.code, "not-confirmed");
    assert.equal(s.browser.state.clicked, 1);
    assert.equal(s.events.filter(e => e.type === "asked").length, 2);
  } finally { s.done(); }
});

test("controller: a redirect or navigation off the granted site resets the page", async () => {
  const s = setup();
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "read" });
    const result = await s.tool("browser_navigate")({ url: "https://example.com/out" });
    assert.equal(result.error.code, "left-scope");
    assert.equal(s.browser.state.href, "about:blank");
    assert.equal((await s.tool("browser_navigate")({ url: "http://example.com/" })).error.code, "bad-url");
    assert.equal((await s.tool("browser_navigate")({ url: "file:///C:/Windows/win.ini" })).error.code, "bad-url");
  } finally { s.done(); }
});

test("controller: kill switch stops control, closes the browser and discards in-flight results", async () => {
  const s = setup();
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "act" });
    await s.tool("browser_navigate")({ url: "https://example.com/" });
    const slow = s.browser.describe;
    s.browser.describe = async selector => { s.controller.handleCommand({ type: "control-kill" }); return slow(selector); };
    const result = await s.tool("browser_click")({ selector: "#go" });
    assert.equal(result.error.code, "stopped");
    assert.ok(s.browser.state.closed >= 1);
    assert.equal(s.controller.state().killed, true);
    assert.equal((await s.tool("browser_navigate")({ url: "https://example.com/" })).error.code, "no-consent");
    assert.ok(s.events.some(e => e.type === "control-state" && e.killed));
  } finally { s.done(); }
});

test("controller: app control uses scopes, refuses shells and password elements, and never speaks", async () => {
  const s = setup({ answers: [false] });
  try {
    assert.throws(() => s.controller.handleCommand({ type: "control-grant", kind: "app", target: "powershell", mode: "act" }), /cannot be granted/);
    s.controller.handleCommand({ type: "control-grant", kind: "app", target: "notepad", mode: "act" });
    assert.equal((await s.tool("ui_open_app")({ app: "notepad" })).ok, true);
    assert.equal((await s.tool("ui_open_app")({ app: "calc" })).error.code, "no-consent");
    const read = await s.tool("ui_read")({ app: "notepad" });
    assert.equal(read.elements.find(e => e.name === "Password").blocked, true);
    assert.equal(read.elements.find(e => e.name === "Password").value, undefined);
    assert.equal((await s.tool("ui_type")({ app: "notepad", name: "Secret", text: "x" })).error.code, "credential");
    assert.equal((await s.tool("ui_type")({ app: "notepad", name: "Body", text: "hello" })).ok, true);
    assert.equal((await s.tool("ui_invoke")({ app: "notepad", name: "Save" })).ok, true);
    assert.equal((await s.tool("ui_invoke")({ app: "notepad", name: "Send" })).error.code, "not-confirmed");
    assert.equal(s.uia.calls.filter(c => c[0] === "invoke").length, 1);
    assert.equal((await s.tool("ui_read")({ app: "powershell" })).error.code, "sensitive-app");
  } finally { s.done(); }
});

test("controller: an expired grant stops working and closes the browser", async () => {
  const s = setup();
  try {
    s.controller.handleCommand({ type: "control-grant", kind: "site", target: "example.com", mode: "read", minutes: 1 });
    await s.tool("browser_navigate")({ url: "https://example.com/" });
    s.now.advance(61000);
    assert.equal((await s.tool("browser_read")({})).error.code, "no-consent");
    assert.equal((await s.tool("browser_navigate")({ url: "https://example.com/" })).error.code, "no-consent");
    assert.ok(s.browser.state.closed >= 1);
  } finally { s.done(); }
});

test("off by default: settings are disabled, the tool allowlist is unchanged, and extras must be declared", () => {
  const data = scratch();
  try {
    assert.equal(loadControlSettings(data).enabled, false);
    assert.equal(COORDINATOR_TOOLS.length, 22);
    for (const name of CONTROL_TOOL_NAMES) assert.ok(!COORDINATOR_TOOLS.includes(name));
    const base = COORDINATOR_TOOLS.map(name => ({ name }));
    assert.doesNotThrow(() => coordinatorSpec(base, "", () => false, scratch()));
    const withControl = [...base, ...CONTROL_TOOL_NAMES.map(name => ({ name }))];
    assert.throws(() => coordinatorSpec(withControl, "", () => false, scratch()), /allowlist/);
    assert.doesNotThrow(() => coordinatorSpec(withControl, "", () => false, scratch(), undefined, undefined, CONTROL_TOOL_NAMES));
    assert.throws(() => coordinatorSpec(base, "", () => false, scratch(), undefined, undefined, CONTROL_TOOL_NAMES), /allowlist/);
  } finally { rmSync(data, { recursive: true, force: true }); }
});

test("browser: only a fixed method allow-list is reachable (no screenshots, screencasts, cookies, storage or input injection)", async () => {
  for (const banned of ["Page.captureScreenshot", "Page.startScreencast", "Network.getAllCookies", "Storage.getCookies", "Input.dispatchKeyEvent", "DOM.getDocument", "Browser.close", "Page.printToPDF"])
    assert.ok(!ALLOWED_METHODS.has(banned), banned);
  const browser = new EdgeBrowser({ dataDir: scratch(), edgePath: "unused" });
  await assert.rejects(browser.send("Page.captureScreenshot"), /not permitted/);
  await assert.rejects(browser.send("Network.getAllCookies"), /not permitted/);
});

// Real Edge, a throw-away profile and a local test page served from 127.0.0.1. Skipped when Edge is not installed.
test("browser: real Edge drives a local test page under the consent rules", { skip: findEdge() ? false : "Edge not installed", timeout: 90000 }, async () => {
  const page = `<!doctype html><title>Test page</title><body><h1>Local test</h1><a href="/out">out</a>
    <input id="q" type="text" placeholder="Search"><button id="go" type="button" onclick="document.getElementById('r').textContent='clicked:'+document.getElementById('q').value">Next</button>
    <p id="r">idle</p><form><input id="pw" type="password" value="hunter2"><input id="u" type="text"></form>`;
  const server = http.createServer((req, res) => {
    if (req.url === "/out") { res.writeHead(302, { Location: `http://localhost:${server.address().port}/` }); return res.end(); }
    res.writeHead(200, { "Content-Type": "text/html" }); res.end(page);
  });
  await new Promise(r => server.listen(0, "127.0.0.1", r));
  const port = server.address().port;
  const data = scratch();
  const browser = new EdgeBrowser({ dataDir: data, headless: true });
  const controller = createController({ data, browser, uia: fakeUia(), confirm: async () => false });
  const tool = name => controller.tools.find(t => t.name === name).handler;
  try {
    assert.equal((await tool("browser_navigate")({ url: `http://127.0.0.1:${port}/` })).error.code, "no-consent");
    controller.handleCommand({ type: "control-grant", kind: "site", target: "127.0.0.1", mode: "act", minutes: 5 });
    const nav = await tool("browser_navigate")({ url: `http://127.0.0.1:${port}/` });
    assert.equal(nav.ok, true, JSON.stringify(nav));
    assert.equal(nav.title, "Test page");
    const read = await tool("browser_read")({});
    assert.match(read.text, /Local test/);
    assert.ok(!JSON.stringify(read).includes("hunter2"), "password value is never returned");
    assert.equal(read.controls.find(c => c.blocked)?.tag, "input");
    assert.equal((await tool("browser_type")({ selector: "#q", text: "hello" })).ok, true);
    assert.equal((await tool("browser_click")({ selector: "#go" })).ok, true);
    assert.match((await tool("browser_read")({ selector: "#r" })).text, /clicked:hello/);
    assert.equal((await tool("browser_type")({ selector: "#pw", text: "x" })).error.code, "credential");
    assert.equal((await tool("browser_type")({ selector: "#u", text: "x" })).error.code, "credential", "a sign-in form is refused as a whole");
    const out = await tool("browser_navigate")({ url: `http://127.0.0.1:${port}/out` });
    assert.equal(out.error.code, "left-scope");
    controller.handleCommand({ type: "control-kill" });
    await new Promise(r => setTimeout(r, 1500));
    assert.equal(browser.running, false);
  } finally {
    await controller.shutdown();
    server.close();
    rmSync(data, { recursive: true, force: true });
  }
});
