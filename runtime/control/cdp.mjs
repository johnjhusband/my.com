import { spawn } from "node:child_process";
import { existsSync, readFileSync, mkdirSync, rmSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { randomBytes } from "node:crypto";

// Browser control over the Chrome DevTools Protocol, driving a DEDICATED Edge instance that myDot starts itself:
//  - its own throw-away profile folder (no cookies, saved passwords or sessions of the user's real Edge),
//  - remote debugging bound to 127.0.0.1 on a random port. The port is not secret: any local process can read /json/list
//    and connect, so the method allow-list below protects against the model, not against other software on this computer,
//  - a fixed method allow-list, so screenshots, screencasts, cookie or storage reads, input injection and file access are
//    unreachable (not merely discouraged),
//  - page scripts are fixed templates; the model supplies only data (a selector or text) that is JSON-encoded into them.
/** The only CDP methods the browser wrapper will send; anything else is rejected. @type {Set<string>} */
export const ALLOWED_METHODS = new Set(["Page.enable", "Page.navigate", "Page.bringToFront", "Runtime.evaluate"]);

const EDGE_PATHS = [
  join(process.env["ProgramFiles(x86)"] ?? "C:\\Program Files (x86)", "Microsoft", "Edge", "Application", "msedge.exe"),
  join(process.env.ProgramFiles ?? "C:\\Program Files", "Microsoft", "Edge", "Application", "msedge.exe")
];
/** @returns {string|null} Path of the installed Microsoft Edge executable, or null when none is found. */
export const findEdge = () => EDGE_PATHS.find(existsSync) ?? null;

// Page-side fingerprint of an element: what the credential and irreversible-action guards judged. describe() reports it and
// click/type re-compute it, so an element swapped in by the page after the checks is refused.
const FINGERPRINT = `(el) => {
    const form = el.closest("form");
    const pw = "input[type=password]";
    const signIn = !!(el.matches(pw) || (form ? form.querySelector(pw) : false));
    const labelEl = el.labels && el.labels[0];
    const label = ((el.getAttribute("aria-label") || (labelEl && labelEl.innerText) || el.innerText || el.title || el.alt || el.value || "") + "").trim().slice(0, 120);
    return JSON.stringify([el.tagName.toLowerCase(), el.type || "", el.name || "", el.id || "", el.autocomplete || "", el.placeholder || "", label, signIn]);
  }`;

// Fixed page-side function templates evaluated by EdgeBrowser; callers pass only JSON-encoded data as the argument.
const SCRIPTS = {
  location: `() => ({ href: location.href, title: document.title, ready: document.readyState })`,
  describe: `(sel) => {
    const el = document.querySelector(sel);
    if (!el) return { found: false };
    const form = el.closest("form");
    const pw = "input[type=password]";
    const signIn = !!(el.matches(pw) || (form ? form.querySelector(pw) : false));
    const labelEl = el.labels && el.labels[0];
    const label = ((el.getAttribute("aria-label") || (labelEl && labelEl.innerText) || el.innerText || el.title || el.alt || el.value || "") + "").trim().slice(0, 120);
    window.__mydotTarget = el;
    return { found: true, fingerprint: (${FINGERPRINT})(el), tag: el.tagName.toLowerCase(), type: el.type || "", name: el.name || "", id: el.id || "", autocomplete: el.autocomplete || "",
      placeholder: el.placeholder || "", label, signIn, disabled: !!el.disabled, editable: el.tagName === "INPUT" || el.tagName === "TEXTAREA" };
  }`,
  click: `(expected) => { const el = window.__mydotTarget; window.__mydotTarget = null; if (!el || !el.isConnected || (${FINGERPRINT})(el) !== expected) return { ok: false }; el.click(); return { ok: true }; }`,
  type: `(arg) => {
    const el = window.__mydotTarget; window.__mydotTarget = null;
    if (!el || !el.isConnected || (${FINGERPRINT})(el) !== arg.expected) return { ok: false };
    const text = arg.text;
    el.focus();
    const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    Object.getOwnPropertyDescriptor(proto, "value").set.call(el, text);
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
    return { ok: true };
  }`,
  read: `(arg) => {
    const root = arg.selector ? document.querySelector(arg.selector) : document.body;
    if (!root) return { found: false };
    const text = (root.innerText || "").slice(0, arg.max);
    const controls = [];
    let n = 0;
    for (const el of document.querySelectorAll("a[href],button,input,textarea,select,[role=button]")) {
      if (n >= 60) break;
      el.setAttribute("data-mydot-ref", String(n));
      const labelEl = el.labels && el.labels[0];
      controls.push({ ref: '[data-mydot-ref="' + n + '"]', tag: el.tagName.toLowerCase(), type: el.type || "", name: el.name || "", id: el.id || "",
        autocomplete: el.autocomplete || "", placeholder: el.placeholder || "",
        label: ((el.getAttribute("aria-label") || (labelEl && labelEl.innerText) || el.innerText || el.title || "") + "").trim().slice(0, 80),
        href: el.tagName === "A" ? el.href : undefined });
      n++;
    }
    return { found: true, href: location.href, title: document.title, text, truncated: (root.innerText || "").length > arg.max, controls };
  }`
};

const delay = ms => new Promise(r => setTimeout(r, ms));

/** A dedicated, throw-away Edge instance controlled over a restricted CDP connection; the profile folder is deleted on close(). */
export class EdgeBrowser {
  #child = null;
  #socket = null;
  #pending = new Map();
  #next = 1;
  #profile = null;
  #fingerprint = null;

  /**
   * @param {{edgePath?:string|null, dataDir:string, headless?:boolean, spawnFn?:Function, WebSocketImpl?:Function, fetchFn?:Function, extraArgs?:string[]}} options
   *   dataDir holds the temporary profile; the other overrides are injectable for tests.
   */
  constructor({ edgePath = findEdge(), dataDir, headless = false, spawnFn = spawn, WebSocketImpl = globalThis.WebSocket, fetchFn = globalThis.fetch, extraArgs = [] } = {}) {
    Object.assign(this, { edgePath, dataDir, headless, spawnFn, WebSocketImpl, fetchFn, extraArgs });
  }

  /** @returns {boolean} True while Edge is started and the page socket is connected. */
  get running() { return this.#child != null && this.#socket != null; }

  /**
   * Starts Edge with a fresh profile and loopback debugging, then connects to its page. No-op when already running.
   * @returns {Promise<void>}
   * @throws {Error} When Edge is missing, does not open its port or a page, or reports a non-loopback address (Edge is closed first).
   */
  async open() {
    if (this.running) return;
    if (!this.edgePath) throw new Error("Microsoft Edge was not found on this computer.");
    try {
      for (const name of readdirSync(this.dataDir)) if (/^edge-profile-[0-9a-f]{12}$/.test(name)) rmSync(join(this.dataDir, name), { recursive: true, force: true });
    } catch { /* leftovers from a crashed run are best-effort */ }
    this.#profile = join(this.dataDir, `edge-profile-${randomBytes(6).toString("hex")}`);
    mkdirSync(this.#profile, { recursive: true });
    const args = ["--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1", `--user-data-dir=${this.#profile}`,
      "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync", "--disable-background-networking",
      ...(this.headless ? ["--headless=new"] : []), ...this.extraArgs, "about:blank"];
    this.#child = this.spawnFn(this.edgePath, args, { stdio: "ignore", windowsHide: false });
    this.#child.on("exit", () => { this.#child = null; this.#socket = null; });
    const portFile = join(this.#profile, "DevToolsActivePort");
    let port = null;
    for (let i = 0; i < 150 && !port; i++) {
      await delay(100);
      if (existsSync(portFile)) port = Number(readFileSync(portFile, "utf8").split(/\r?\n/)[0]) || null;
    }
    if (!port) { await this.close(); throw new Error("Edge did not open its control port."); }
    let target = null;
    for (let i = 0; i < 50 && !target; i++) {
      try {
        const targets = await (await this.fetchFn(`http://127.0.0.1:${port}/json/list`)).json();
        target = targets.find(t => t.type === "page" && t.webSocketDebuggerUrl);
      } catch { /* not ready */ }
      if (!target) await delay(100);
    }
    if (!target) { await this.close(); throw new Error("Edge opened no page to control."); }
    const url = new URL(target.webSocketDebuggerUrl);
    if (url.hostname !== "127.0.0.1" && url.hostname !== "localhost") { await this.close(); throw new Error("Refusing a non-loopback debugging address."); }
    this.#socket = new this.WebSocketImpl(target.webSocketDebuggerUrl);
    await new Promise((resolve, reject) => { this.#socket.onopen = resolve; this.#socket.onerror = () => reject(new Error("Could not connect to Edge.")); });
    this.#socket.onmessage = event => {
      let message;
      try { message = JSON.parse(String(event.data)); } catch { return; }
      const waiter = this.#pending.get(message.id);
      if (!waiter) return;
      this.#pending.delete(message.id);
      message.error ? waiter.reject(new Error(message.error.message)) : waiter.resolve(message.result);
    };
    await this.send("Page.enable");
  }

  /**
   * Sends one CDP command (20 s timeout).
   * @param {string} method Must be in ALLOWED_METHODS.
   * @param {object} [params] Method parameters.
   * @returns {Promise<object>} The CDP result; rejects for a disallowed method, a closed browser, a CDP error or a timeout.
   */
  send(method, params = {}) {
    if (!ALLOWED_METHODS.has(method)) return Promise.reject(new Error(`Browser method ${method} is not permitted.`));
    if (!this.#socket) return Promise.reject(new Error("The browser is not open."));
    const id = this.#next++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.#pending.delete(id); reject(new Error(`${method} timed out.`)); }, 20000);
      this.#pending.set(id, { resolve: v => { clearTimeout(timer); resolve(v); }, reject: e => { clearTimeout(timer); reject(e); } });
      this.#socket.send(JSON.stringify({ id, method, params }));
    });
  }

  // Evaluates a fixed SCRIPTS template in the page with the JSON-encoded argument and returns its value.
  async #run(script, arg) {
    const expression = `(${SCRIPTS[script]})(${arg === undefined ? "" : JSON.stringify(arg)})`;
    const result = await this.send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: false });
    if (result.exceptionDetails) throw new Error("The page script failed.");
    return result.result?.value;
  }

  /** @returns {Promise<{href:string,title:string,ready:string}>} Current page address, title and readyState. */
  location() { return this.#run("location"); }
  /** Finds an element and remembers it as the target for click()/type(). @param {string} selector CSS selector. @returns {Promise<object>} {found, tag, type, name, id, label, signIn, disabled, editable, ...}. */
  async describe(selector) {
    const found = await this.#run("describe", String(selector));
    this.#fingerprint = found?.found ? found.fingerprint : null;
    delete found?.fingerprint;
    return found;
  }
  /** Clicks the element last returned by describe() (one use). @returns {Promise<{ok:boolean}>} */
  click() { const expected = this.#fingerprint; this.#fingerprint = null; return expected ? this.#run("click", expected) : Promise.resolve({ ok: false }); }
  /** Sets the value of the element last returned by describe() and fires input/change events (one use). @param {string} text @returns {Promise<{ok:boolean}>} */
  type(text) { const expected = this.#fingerprint; this.#fingerprint = null; return expected ? this.#run("type", { expected, text: String(text) }) : Promise.resolve({ ok: false }); }
  /** @param {string} [selector] Optional CSS root. @param {number} [max] Text limit, clamped to 100..20000. @returns {Promise<object>} {found, href, title, text, truncated, controls[]} with up to 60 controls tagged by data-mydot-ref. */
  read(selector, max = 16000) { return this.#run("read", { selector: selector || null, max: Math.min(20000, Math.max(100, max)) }); }

  /** Opens the browser if needed, loads a URL and waits (up to about 10 s) for it to finish loading. @param {string} url @returns {Promise<{href:string,title:string,ready:string}>} @throws {Error} When the page cannot be loaded. */
  async navigate(url) {
    await this.open();
    const result = await this.send("Page.navigate", { url });
    if (result.errorText) throw new Error(`Could not load the page: ${result.errorText}`);
    for (let i = 0; i < 100; i++) {
      await delay(100);
      try { if ((await this.location()).ready === "complete") break; } catch { /* navigating */ }
    }
    return this.location();
  }

  /** Resets the page to about:blank; errors are ignored. @returns {Promise<void>} */
  async blank() { try { await this.send("Page.navigate", { url: "about:blank" }); } catch { /* closing */ } }

  /** Closes the socket, kills the Edge process tree, rejects pending commands and deletes the temporary profile. @returns {Promise<void>} */
  async close() {
    const child = this.#child;
    this.#child = null;
    try { this.#socket?.close(); } catch { /* closing */ }
    this.#socket = null;
    for (const waiter of this.#pending.values()) waiter.reject(new Error("The browser was closed."));
    this.#pending.clear();
    if (child?.pid) {
      await new Promise(resolve => {
        const killer = this.spawnFn("taskkill", ["/PID", String(child.pid), "/T", "/F"], { stdio: "ignore", windowsHide: true });
        killer.on("exit", resolve); killer.on("error", resolve);
      });
    }
    if (this.#profile) {
      for (let i = 0; i < 10; i++) {
        try { rmSync(this.#profile, { recursive: true, force: true }); break; } catch { await delay(200); }
      }
      this.#profile = null;
    }
  }
}
