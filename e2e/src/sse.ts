export type SseEvent = {
  readonly id: string | undefined;
  readonly event: string;
  readonly data: string;
};

type Waiter = {
  readonly resolve: () => void;
};

export class SseStream {
  readonly status: number;
  readonly headers: Headers;
  readonly events: SseEvent[] = [];
  readonly comments: string[] = [];
  readonly #controller: AbortController;
  readonly #waiters = new Set<Waiter>();
  #buffer = "";
  #ended = false;
  #error: string | undefined;

  private constructor(status: number, headers: Headers, controller: AbortController) {
    this.status = status;
    this.headers = headers;
    this.#controller = controller;
  }

  static async open(url: string, headers: Readonly<Record<string, string>>): Promise<SseStream> {
    const controller = new AbortController();
    const response = await fetch(url, {
      headers: { accept: "text/event-stream", ...headers },
      signal: controller.signal,
    });
    const stream = new SseStream(response.status, response.headers, controller);
    if (response.body === null || response.status !== 200) {
      stream.#error = `${response.status} ${await response.text().catch(() => "")}`.slice(0, 600);
      stream.#ended = true;
      return stream;
    }
    void stream.#pump(response.body);
    return stream;
  }

  get failure(): string | undefined {
    return this.#error;
  }

  async #pump(body: ReadableStream<Uint8Array>): Promise<void> {
    const decoder = new TextDecoder();
    try {
      for await (const chunk of body) {
        this.#ingest(decoder.decode(chunk, { stream: true }));
      }
    } catch (error) {
      if (!this.#controller.signal.aborted) {
        this.#error = error instanceof Error ? error.message : String(error);
      }
    } finally {
      this.#ended = true;
      this.#notify();
    }
  }

  #ingest(text: string): void {
    this.#buffer += text.replace(/\r\n/g, "\n");
    let boundary = this.#buffer.indexOf("\n\n");
    while (boundary >= 0) {
      const block = this.#buffer.slice(0, boundary);
      this.#buffer = this.#buffer.slice(boundary + 2);
      this.#parse(block);
      boundary = this.#buffer.indexOf("\n\n");
    }
    this.#notify();
  }

  #parse(block: string): void {
    let id: string | undefined;
    let event = "message";
    const data: string[] = [];
    for (const line of block.split("\n")) {
      if (line.startsWith(":")) {
        this.comments.push(line.slice(1).trim());
        continue;
      }
      const colon = line.indexOf(":");
      const name = colon < 0 ? line : line.slice(0, colon);
      const value = colon < 0 ? "" : line.slice(colon + 1).replace(/^ /, "");
      if (name === "id") {
        id = value;
      } else if (name === "event") {
        event = value;
      } else if (name === "data") {
        data.push(value);
      }
    }
    if (data.length > 0 || id !== undefined) {
      this.events.push({ id, event, data: data.join("\n") });
    }
  }

  #notify(): void {
    for (const waiter of [...this.#waiters]) {
      waiter.resolve();
    }
  }

  async until(predicate: () => boolean, timeoutMs: number, label: string): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (!predicate()) {
      if (this.#ended) {
        throw new Error(`${label}: stream ended (${this.#error ?? "closed"}) after ${this.events.length} events`);
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) {
        throw new Error(`${label}: timed out after ${timeoutMs}ms with ${this.events.length} events and comments [${this.comments.join(", ")}]`);
      }
      await new Promise<void>((resolve) => {
        const waiter: Waiter = {
          resolve: () => {
            clearTimeout(timer);
            this.#waiters.delete(waiter);
            resolve();
          },
        };
        const timer = setTimeout(waiter.resolve, Math.min(remaining, 250));
        this.#waiters.add(waiter);
      });
    }
  }

  async take(count: number, timeoutMs: number, label: string): Promise<SseEvent[]> {
    await this.until(() => this.events.length >= count, timeoutMs, label);
    return this.events.slice(0, count);
  }

  close(): void {
    this.#controller.abort();
  }
}
