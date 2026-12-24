import { spawn } from "node:child_process";
import { existsSync, readFileSync, mkdirSync, rmSync } from "node:fs";
import { join } from "node:path";
import { randomBytes } from "node:crypto";

// Browser control over the Chrome DevTools Protocol, driving a DEDICATED Edge instance that myDot starts itself:
//  - its own throw-away profile folder (no cookies, saved passwords or sessions of the user's real Edge),
//  - remote debugging bound to 127.0.0.1 on a random port; the page socket path carries a random id only this process learns
//    from the profile's DevToolsActivePort file,
//  - a fixed method allow-list, so screenshots, screencasts, cookie or storage reads, input injection and file access are
//    unreachable (not merely discouraged),
//  - page scripts are fixed templates; the model supplies only data (a selector or text) that is JSON-encoded into them.
export const ALLOWED_METHODS = new Set(["Page.enable", "Page.navigate", "Page.bringToFront", "Runtime.evaluate"]);

const EDGE_PATHS = [
  join(process.env["ProgramFiles(x86)"] ?? "C:\\Program Files (x86)", "Microsoft", "Edge", "Application", "msedge.exe"),
  join(process.env.ProgramFiles ?? "C:\\Program Files", "Microsoft", "Edge", "Application", "msedge.exe")
];
export const findEdge = () => EDGE_PATHS.find(existsSync) ?? null;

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
    return { found: true, tag: el.tagName.toLowerCase(), type: el.type || "", name: el.name || "", id: el.id || "", autocomplete: el.autocomplete || "",
      placeholder: el.placeholder || "", label, signIn, disabled: !!el.disabled, editable: el.tagName === "INPUT" || el.tagName === "TEXTAREA" };
  }`,
  click: `() => { const el = window.__mydotTarget; window.__mydotTarget = null; if (!el || !el.isConnected) return { ok: false }; el.click(); return { ok: true }; }`,
  type: `(text) => {
    const el = window.__mydotTarget; window.__mydotTarget = null;
    if (!el || !el.isConnected) return { ok: false };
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

export class EdgeBrowser {
  #child = null;
  #socket = null;
  #pending = new Map();
  #next = 1;
  #profile = null;

  constructor({ edgePath = findEdge(), dataDir, headless = false, spawnFn = spawn, WebSocketImpl = globalThis.WebSocket, fetchFn = globalThis.fetch, extraArgs = [] } = {}) {
    Object.assign(this, { edgePath, dataDir, headless, spawnFn, WebSocketImpl, fetchFn, extraArgs });
  }

  get running() { return this.#child != null && this.#socket != null; }

  async open() {
    if (this.running) return;
    if (!this.edgePath) throw new Error("Microsoft Edge was not found on this computer.");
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
      const message = JSON.parse(String(event.data));
      const waiter = this.#pending.get(message.id);
      if (!waiter) return;
      this.#pending.delete(message.id);
      message.error ? waiter.reject(new Error(message.error.message)) : waiter.resolve(message.result);
    };
    await this.send("Page.enable");
  }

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

  async #run(script, arg) {
    const expression = `(${SCRIPTS[script]})(${arg === undefined ? "" : JSON.stringify(arg)})`;
    const result = await this.send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: false });
    if (result.exceptionDetails) throw new Error("The page script failed.");
    return result.result?.value;
  }

  location() { return this.#run("location"); }
  describe(selector) { return this.#run("describe", String(selector)); }
  click() { return this.#run("click"); }
  type(text) { return this.#run("type", String(text)); }
  read(selector, max = 16000) { return this.#run("read", { selector: selector || null, max: Math.min(20000, Math.max(100, max)) }); }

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

  async blank() { try { await this.send("Page.navigate", { url: "about:blank" }); } catch { /* closing */ } }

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
