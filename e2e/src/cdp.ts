import { spawn, type ChildProcess } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { waitForDevtools } from "./chromium.ts";

export type BrowserIssue = {
  readonly kind: "exception" | "console" | "http";
  readonly text: string;
};

export type DialogRecord = {
  readonly type: string;
  readonly message: string;
};

type CdpMessage = {
  readonly id?: number;
  readonly method?: string;
  readonly params?: Record<string, unknown>;
  readonly result?: Record<string, unknown>;
  readonly error?: { readonly message: string };
};

type Pending = {
  readonly resolve: (value: Record<string, unknown>) => void;
  readonly reject: (error: Error) => void;
  readonly method: string;
};

type RemoteObject = {
  readonly type?: string;
  readonly value?: unknown;
  readonly objectId?: string;
  readonly description?: string;
};

type ExceptionDetails = {
  readonly text?: string;
  readonly exception?: RemoteObject;
  readonly url?: string;
  readonly lineNumber?: number;
};

const delay = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

const describeException = (details: ExceptionDetails): string => {
  const where = details.url === undefined ? "" : ` at ${details.url}:${String(details.lineNumber ?? 0)}`;
  return `${details.exception?.description ?? details.text ?? "uncaught exception"}${where}`;
};

export class Browser {
  readonly issues: BrowserIssue[] = [];
  readonly dialogs: DialogRecord[] = [];
  readonly #child: ChildProcess;
  readonly #userDataDir: string;
  readonly #pending = new Map<number, Pending>();
  readonly #listeners = new Set<(message: CdpMessage) => void>();
  #socket: WebSocket | undefined;
  #nextId = 1;
  #closed = false;

  private constructor(child: ChildProcess, userDataDir: string) {
    this.#child = child;
    this.#userDataDir = userDataDir;
  }

  static async launch(binary: string): Promise<Browser> {
    const userDataDir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-chromium-"));
    const child = spawn(binary, [
      "--headless=new",
      "--no-sandbox",
      "--disable-gpu",
      "--disable-dev-shm-usage",
      "--no-first-run",
      "--no-default-browser-check",
      "--disable-extensions",
      "--disable-background-networking",
      "--disable-component-update",
      "--disable-sync",
      "--remote-debugging-port=0",
      `--user-data-dir=${userDataDir}`,
      "--window-size=1280,900",
      "about:blank",
    ], { stdio: ["ignore", "ignore", "pipe"], detached: true });
    const browser = new Browser(child, userDataDir);
    try {
      const endpoint = new URL(await waitForDevtools(child, 20_000));
      const targets: unknown = await (await fetch(`http://${endpoint.host}/json/list`)).json();
      const page = (Array.isArray(targets) ? targets : []).find(
        (t: unknown): t is { type: string; webSocketDebuggerUrl: string } =>
          typeof t === "object" && t !== null && "type" in t && t.type === "page" && "webSocketDebuggerUrl" in t,
      );
      if (page === undefined) {
        throw new Error("chromium exposed no page target");
      }
      await browser.#connect(page.webSocketDebuggerUrl);
      return browser;
    } catch (error) {
      await browser.close();
      throw error;
    }
  }

  async #connect(url: string): Promise<void> {
    const socket = new WebSocket(url);
    await new Promise<void>((resolve, reject) => {
      socket.addEventListener("open", () => resolve(), { once: true });
      socket.addEventListener("error", () => reject(new Error(`could not connect to ${url}`)), { once: true });
    });
    socket.addEventListener("message", (event) => this.#receive(String(event.data)));
    socket.addEventListener("close", () => {
      for (const pending of this.#pending.values()) {
        pending.reject(new Error(`CDP socket closed during ${pending.method}`));
      }
      this.#pending.clear();
    });
    this.#socket = socket;
    this.#listeners.add((message) => this.#track(message));
    await Promise.all([
      this.send("Page.enable"),
      this.send("Runtime.enable"),
      this.send("Log.enable"),
      this.send("Network.enable"),
      this.send("DOM.enable"),
    ]);
  }

  #receive(raw: string): void {
    const message = JSON.parse(raw) as CdpMessage;
    if (message.id !== undefined) {
      const pending = this.#pending.get(message.id);
      this.#pending.delete(message.id);
      if (message.error !== undefined) {
        pending?.reject(new Error(`${pending.method}: ${message.error.message}`));
      } else {
        pending?.resolve(message.result ?? {});
      }
      return;
    }
    for (const listener of [...this.#listeners]) {
      listener(message);
    }
  }

  #track(message: CdpMessage): void {
    const params = message.params ?? {};
    if (message.method === "Runtime.exceptionThrown") {
      this.issues.push({ kind: "exception", text: describeException((params["exceptionDetails"] ?? {}) as ExceptionDetails) });
    } else if (message.method === "Runtime.consoleAPICalled" && params["type"] === "error") {
      const args = (params["args"] ?? []) as RemoteObject[];
      this.issues.push({ kind: "console", text: args.map((a) => String(a.value ?? a.description ?? "")).join(" ") });
    } else if (message.method === "Log.entryAdded") {
      const entry = (params["entry"] ?? {}) as { level?: string; text?: string; url?: string };
      if (entry.level === "error") {
        this.issues.push({ kind: "console", text: `${entry.text ?? ""} ${entry.url ?? ""}`.trim() });
      }
    } else if (message.method === "Network.responseReceived") {
      const response = (params["response"] ?? {}) as { status?: number; url?: string };
      if ((response.status ?? 0) >= 400) {
        this.issues.push({ kind: "http", text: `${String(response.status)} ${response.url ?? ""}` });
      }
    } else if (message.method === "Page.javascriptDialogOpening") {
      this.dialogs.push({ type: String(params["type"]), message: String(params["message"]) });
      void this.send("Page.handleJavaScriptDialog", { accept: true }).catch(() => undefined);
    }
  }

  send(method: string, params: Record<string, unknown> = {}): Promise<Record<string, unknown>> {
    const socket = this.#socket;
    if (socket === undefined || socket.readyState !== WebSocket.OPEN) {
      return Promise.reject(new Error(`CDP socket is not open for ${method}`));
    }
    const id = this.#nextId++;
    return new Promise((resolve, reject) => {
      this.#pending.set(id, { resolve, reject, method });
      socket.send(JSON.stringify({ id, method, params }));
    });
  }

  #nextEvent(method: string, timeoutMs: number): Promise<Record<string, unknown>> {
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#listeners.delete(listener);
        reject(new Error(`${method} did not fire within ${timeoutMs}ms`));
      }, timeoutMs);
      const listener = (message: CdpMessage): void => {
        if (message.method === method) {
          clearTimeout(timer);
          this.#listeners.delete(listener);
          resolve(message.params ?? {});
        }
      };
      this.#listeners.add(listener);
    });
  }

  async goto(url: string, timeoutMs = 15_000): Promise<void> {
    const loaded = this.#nextEvent("Page.loadEventFired", timeoutMs);
    const result = await this.send("Page.navigate", { url });
    if (typeof result["errorText"] === "string" && result["errorText"].length > 0) {
      loaded.catch(() => undefined);
      throw new Error(`navigate ${url}: ${result["errorText"]}`);
    }
    await loaded;
  }

  async evalJs<T = unknown>(expression: string): Promise<T> {
    const result = await this.send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
    const details = result["exceptionDetails"] as ExceptionDetails | undefined;
    if (details !== undefined) {
      throw new Error(`evaluate failed: ${describeException(details)} in ${expression.slice(0, 200)}`);
    }
    return (result["result"] as RemoteObject | undefined)?.value as T;
  }

  async waitFor<T = unknown>(fnExpr: string, timeoutMs: number, label: string): Promise<T> {
    const deadline = Date.now() + timeoutMs;
    let last = "";
    while (Date.now() < deadline) {
      try {
        const value = await this.evalJs<T>(`(() => { try { return (${fnExpr}); } catch { return undefined; } })()`);
        if (value !== undefined && value !== null && value !== false && value !== "") {
          return value;
        }
      } catch (error) {
        last = error instanceof Error ? error.message : String(error);
      }
      await delay(100);
    }
    const snapshot = await this.evalJs<string>(`location.pathname + location.search + " :: " + (document.body?.innerText ?? "").replace(/\\s+/g, " ").slice(0, 900)`).catch(() => last);
    throw new Error(`${label}: timed out after ${timeoutMs}ms waiting for ${fnExpr} (page ${snapshot})`);
  }

  async #element(selector: string): Promise<string> {
    await this.waitFor(`document.querySelector(${JSON.stringify(selector)}) !== null`, 10_000, `element ${selector}`);
    const result = await this.send("Runtime.evaluate", { expression: `document.querySelector(${JSON.stringify(selector)})` });
    const objectId = (result["result"] as RemoteObject | undefined)?.objectId;
    if (objectId === undefined) {
      throw new Error(`no element matches ${selector}`);
    }
    return objectId;
  }

  async fill(selector: string, value: string): Promise<void> {
    const objectId = await this.#element(selector);
    await this.send("Runtime.callFunctionOn", {
      objectId,
      functionDeclaration: "function () { this.scrollIntoView({ block: 'center' }); this.focus(); this.value = ''; this.dispatchEvent(new Event('input', { bubbles: true })); }",
    });
    if (value.length > 0) {
      await this.send("Input.insertText", { text: value });
    }
    await this.send("Runtime.callFunctionOn", { objectId, functionDeclaration: "function () { this.dispatchEvent(new Event('change', { bubbles: true })); }" });
  }

  async click(selector: string): Promise<void> {
    const objectId = await this.#element(selector);
    const box = await this.send("Runtime.callFunctionOn", {
      objectId,
      returnByValue: true,
      functionDeclaration: "function () { this.scrollIntoView({ block: 'center' }); const r = this.getBoundingClientRect(); const x = r.left + r.width / 2; const y = r.top + r.height / 2; const hit = document.elementFromPoint(x, y); return { x, y, w: r.width, h: r.height, hits: hit !== null && (hit === this || this.contains(hit)), top: hit === null ? 'nothing' : hit.outerHTML.slice(0, 160) }; }",
    });
    const rect = (box["result"] as RemoteObject | undefined)?.value as { x: number; y: number; w: number; h: number; hits: boolean; top: string } | undefined;
    if (rect === undefined || rect.w === 0 || rect.h === 0) {
      throw new Error(`element ${selector} is not visible`);
    }
    if (!rect.hits) {
      throw new Error(`element ${selector} is covered at (${rect.x}, ${rect.y}) by ${rect.top}`);
    }
    for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) {
      await this.send("Input.dispatchMouseEvent", { type, x: rect.x, y: rect.y, button: "left", clickCount: type === "mouseMoved" ? 0 : 1 });
    }
  }

  async setFiles(selector: string, files: readonly string[]): Promise<void> {
    const objectId = await this.#element(selector);
    await this.send("DOM.setFileInputFiles", { objectId, files });
  }

  #signal(signal: NodeJS.Signals): void {
    const pid = this.#child.pid;
    if (pid === undefined) {
      return;
    }
    try {
      process.kill(-pid, signal);
    } catch {
      return;
    }
  }

  async close(): Promise<void> {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    try {
      this.#socket?.close();
      const child = this.#child;
      if (child.exitCode === null && child.signalCode === null) {
        const exited = new Promise<void>((resolve) => child.once("exit", () => resolve()));
        this.#signal("SIGTERM");
        const timeout = delay(5_000).then(() => "timeout" as const);
        if ((await Promise.race([exited, timeout])) === "timeout") {
          this.#signal("SIGKILL");
          await Promise.race([exited, delay(5_000)]);
        }
      }
      this.#signal("SIGKILL");
    } finally {
      fs.rmSync(this.#userDataDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  }
}
