import { fail } from "./assert.ts";

export type SseEvent = {
  readonly event: string;
  readonly data: string;
  readonly bytes: number;
};

export type SseOpen = {
  readonly token?: string;
  readonly json?: unknown;
  readonly headers?: Readonly<Record<string, string>>;
};

const parseBlock = (block: string): SseEvent | undefined => {
  let event = "message";
  const data: string[] = [];
  for (const line of block.split("\n")) {
    if (line.length === 0 || line.startsWith(":")) {
      continue;
    }
    const colon = line.indexOf(":");
    const name = colon < 0 ? line : line.slice(0, colon);
    const value = colon < 0 ? "" : line.slice(colon + 1).replace(/^ /, "");
    if (name === "event") {
      event = value;
    } else if (name === "data") {
      data.push(value);
    }
  }
  return data.length === 0 && event === "message" ? undefined : { event, data: data.join("\n"), bytes: Buffer.byteLength(block) + 2 };
};

export class SseStream {
  readonly headers: Headers;
  readonly #events: SseEvent[] = [];
  readonly #controller: AbortController;
  readonly #label: string;
  readonly #pump: Promise<void>;
  #cursor = 0;
  #ended = false;
  #wake: (() => void) | undefined;

  private constructor(label: string, response: Response, controller: AbortController) {
    this.headers = response.headers;
    this.#label = label;
    this.#controller = controller;
    this.#pump = this.#read(response);
  }

  static async open(baseUrl: string, path: string, options: SseOpen = {}): Promise<SseStream> {
    const controller = new AbortController();
    const headers = new Headers(options.headers);
    headers.set("accept", "text/event-stream");
    if (options.token !== undefined) {
      headers.set("authorization", `Bearer ${options.token}`);
    }
    if (options.json !== undefined) {
      headers.set("content-type", "application/json");
    }
    const method = options.json === undefined ? "GET" : "POST";
    const label = `${method} ${path.split("?")[0]}`;
    const headersTimer = setTimeout(() => controller.abort(new Error(`${label}: no response headers within 5000ms`)), 5_000);
    let response: Response;
    try {
      response = await fetch(`${baseUrl}${path}`, {
        method,
        headers,
        ...(options.json === undefined ? {} : { body: JSON.stringify(options.json) }),
        signal: controller.signal,
      });
    } finally {
      clearTimeout(headersTimer);
    }
    const stream = new SseStream(label, response, controller);
    if (response.status !== 200 || !(response.headers.get("content-type") ?? "").startsWith("text/event-stream")) {
      await stream.#pump;
      stream.close();
      fail(`${label}: expected 200 text/event-stream but got ${response.status} ${response.headers.get("content-type")} ${stream.#events.map((e) => e.data).join(" ").slice(0, 400)}`);
    }
    return stream;
  }

  async next(label: string, match: (event: SseEvent) => boolean = () => true, timeoutMs = 3_000): Promise<SseEvent> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      while (this.#cursor < this.#events.length) {
        const event = this.#events[this.#cursor];
        this.#cursor += 1;
        if (event !== undefined && match(event)) {
          return event;
        }
      }
      const remaining = deadline - Date.now();
      if (this.#ended || remaining <= 0) {
        const seen = this.#events.map((e) => `${e.event}:${e.data.slice(0, 160)}`).join(" | ");
        fail(`${this.#label} ${label}: no matching event within ${timeoutMs}ms (ended=${this.#ended}); seen ${seen.slice(-1200)}`);
      }
      await this.#waitFor(remaining);
    }
  }

  async json(label: string, eventName: string, match: (body: Record<string, unknown>) => boolean = () => true, timeoutMs = 3_000): Promise<Record<string, unknown>> {
    let parsed: Record<string, unknown> = {};
    await this.next(
      label,
      (event) => {
        if (event.event !== eventName) {
          return false;
        }
        parsed = JSON.parse(event.data) as Record<string, unknown>;
        return match(parsed);
      },
      timeoutMs,
    );
    return parsed;
  }

  get seen(): readonly SseEvent[] {
    return this.#events;
  }

  async closedByServer(timeoutMs: number): Promise<boolean> {
    const deadline = Date.now() + timeoutMs;
    while (!this.#ended && Date.now() < deadline) {
      await this.#waitFor(deadline - Date.now());
    }
    return this.#ended;
  }

  close(): void {
    this.#controller.abort();
  }

  async #read(response: Response): Promise<void> {
    const body = response.body;
    if (body === null) {
      this.#finish();
      return;
    }
    const decoder = new TextDecoder();
    let buffer = "";
    try {
      for await (const chunk of body) {
        buffer += decoder.decode(chunk, { stream: true }).replaceAll("\r\n", "\n");
        let split = buffer.indexOf("\n\n");
        while (split >= 0) {
          const parsed = parseBlock(buffer.slice(0, split));
          buffer = buffer.slice(split + 2);
          if (parsed !== undefined) {
            this.#events.push(parsed);
          }
          split = buffer.indexOf("\n\n");
        }
        this.#notify();
      }
    } catch {
      buffer = "";
    }
    if (buffer.trim().length > 0) {
      this.#events.push({ event: "body", data: buffer, bytes: Buffer.byteLength(buffer) });
    }
    this.#finish();
  }

  #finish(): void {
    this.#ended = true;
    this.#notify();
  }

  #notify(): void {
    const wake = this.#wake;
    this.#wake = undefined;
    wake?.();
  }

  #waitFor(ms: number): Promise<void> {
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        this.#wake = undefined;
        resolve();
      }, Math.max(1, ms));
      this.#wake = () => {
        clearTimeout(timer);
        resolve();
      };
    });
  }
}
