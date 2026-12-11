import type { FetchLike } from "../../../sdk/ts/src/http.ts";

export interface ServerDoc {
  id: string;
  createdAt: string;
  updatedAt: string;
  data: Record<string, unknown>;
  h: string;
}

export interface PendingWrite {
  kind: "insert" | "update" | "delete";
  id: string;
  body: Record<string, unknown>;
  applied: boolean;
  doomed: boolean;
  seq: number;
  resolve: (response: Response) => void;
}

export interface StreamRequest {
  hadResume: boolean;
  resumeNames: string[];
  queryNames: string[];
}

const encoder = new TextEncoder();

function stamp(seq: number): string {
  return new Date(1767225600000 + seq * 1000).toISOString();
}

function jsonResponse(status: number, body: unknown, headers?: Record<string, string>): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json", ...(headers ?? {}) },
  });
}

function abortError(): Error {
  return new DOMException("The operation was aborted.", "AbortError");
}

export class FakeServer {
  readonly docs = new Map<string, ServerDoc>();
  writes: PendingWrite[] = [];
  outbox: { seq: number; delta: Record<string, unknown> }[] = [];
  seq = 0;
  holdStreams = false;
  streamOpen = false;
  streamsOpened = 0;
  streamRequests: StreamRequest[] = [];
  queryNames: string[] = ["q1"];
  extCount = 0;
  lastRejectedInsert: PendingWrite | null = null;
  readonly bugGhost: boolean;
  #controller: ReadableStreamDefaultController<Uint8Array> | null = null;
  #heldStreams: { resolve: (r: Response) => void; open: () => Response }[] = [];
  #shutdown = false;

  constructor(bugGhost: boolean) {
    this.bugGhost = bugGhost;
  }

  get fetch(): FetchLike {
    return (input, init) => this.#fetch(input, init);
  }

  get pendingWrites(): PendingWrite[] {
    return this.writes;
  }

  get lastStream(): StreamRequest | undefined {
    return this.streamRequests[this.streamRequests.length - 1];
  }

  releaseHeldStreams(): void {
    this.holdStreams = false;
    const held = this.#heldStreams.splice(0, this.#heldStreams.length);
    for (const entry of held) {
      entry.resolve(entry.open());
    }
  }

  dropStream(): void {
    const controller = this.#controller;
    this.#controller = null;
    this.streamOpen = false;
    if (controller !== null) {
      try {
        controller.close();
      } catch {
        controller.error(abortError());
      }
    }
  }

  shutdown(): void {
    this.#shutdown = true;
    this.dropStream();
    const held = this.#heldStreams.splice(0, this.#heldStreams.length);
    for (const entry of held) {
      entry.resolve(jsonResponse(503, { code: "service_unavailable", message: "shutdown" }));
    }
    const writes = this.writes.splice(0, this.writes.length);
    for (const write of writes) {
      write.resolve(jsonResponse(503, { code: "service_unavailable", message: "shutdown" }));
    }
  }

  applyOldest(): boolean {
    const write = this.writes.find((candidate) => !candidate.applied);
    if (write === undefined) {
      return false;
    }
    this.#apply(write);
    return true;
  }

  ackOldest(): boolean {
    const write = this.writes[0];
    if (write === undefined) {
      return false;
    }
    if (!write.applied) {
      this.#apply(write);
    }
    this.writes = this.writes.filter((candidate) => candidate !== write);
    if (write.doomed) {
      write.resolve(jsonResponse(404, { code: "document_not_found", message: "document not found" }));
      return true;
    }
    const doc = this.docs.get(write.id);
    const body =
      write.kind === "delete"
        ? { id: write.id, deleted: true }
        : {
            id: write.id,
            createdAt: doc?.createdAt ?? stamp(write.seq),
            updatedAt: doc?.updatedAt ?? stamp(write.seq),
            data: doc?.data ?? {},
          };
    write.resolve(
      jsonResponse(write.kind === "insert" ? 201 : 200, body, {
        "x-terrascale-bookmark": `n1:${write.seq}:${write.seq}`,
      }),
    );
    return true;
  }

  rejectOldest(): boolean {
    const write = this.writes.find((candidate) => !candidate.applied);
    if (write === undefined) {
      return false;
    }
    this.writes = this.writes.filter((candidate) => candidate !== write);
    write.resolve(jsonResponse(422, { code: "validation_error", message: "rejected by tear harness" }));
    if (this.bugGhost && write.kind === "insert") {
      this.lastRejectedInsert = write;
      this.seq++;
      const data: Record<string, unknown> = { ...write.body };
      delete data["id"];
      const row = { id: write.id, h: "ghost", createdAt: stamp(this.seq), updatedAt: stamp(this.seq), data };
      this.#sendFrame(this.seq, { put: [row] });
    }
    return true;
  }

  deliver(): number {
    const frames = this.outbox.splice(0, this.outbox.length);
    for (const frame of frames) {
      this.#sendFrame(frame.seq, frame.delta);
    }
    return frames.length;
  }

  externalChange(): string {
    this.seq++;
    const ids = [...this.docs.keys()].sort();
    const ext = ++this.extCount;
    let doc: ServerDoc;
    const first = ids[0];
    if (first !== undefined) {
      const existing = this.docs.get(first) as ServerDoc;
      doc = { ...existing, updatedAt: stamp(this.seq), h: `h${this.seq}`, data: { ...existing.data, ext } };
      this.docs.set(first, doc);
    } else {
      const id = `ext${ext}`;
      doc = { id, createdAt: stamp(this.seq), updatedAt: stamp(this.seq), data: { ext }, h: `h${this.seq}` };
      this.docs.set(id, doc);
    }
    this.outbox.push({ seq: this.seq, delta: { put: [this.#wire(doc)] } });
    return doc.id;
  }

  #apply(write: PendingWrite): void {
    write.applied = true;
    if (write.kind === "insert") {
      this.seq++;
      write.seq = this.seq;
      const data: Record<string, unknown> = { ...write.body };
      delete data["id"];
      const doc: ServerDoc = {
        id: write.id,
        createdAt: stamp(this.seq),
        updatedAt: stamp(this.seq),
        data,
        h: `h${this.seq}`,
      };
      this.docs.set(write.id, doc);
      this.outbox.push({ seq: this.seq, delta: { put: [this.#wire(doc)] } });
      return;
    }
    const existing = this.docs.get(write.id);
    if (existing === undefined) {
      write.doomed = true;
      write.seq = this.seq;
      return;
    }
    this.seq++;
    write.seq = this.seq;
    if (write.kind === "delete") {
      this.docs.delete(write.id);
      this.outbox.push({ seq: this.seq, delta: { rm: [write.id] } });
      return;
    }
    const data: Record<string, unknown> = { ...existing.data };
    const unset = write.body["$unset"];
    for (const [key, value] of Object.entries(write.body)) {
      if (key !== "$unset" && value !== undefined) {
        data[key] = value;
      }
    }
    if (Array.isArray(unset)) {
      for (const key of unset) {
        if (typeof key === "string") {
          delete data[key];
        }
      }
    }
    const doc: ServerDoc = { ...existing, updatedAt: stamp(this.seq), h: `h${this.seq}`, data };
    this.docs.set(write.id, doc);
    this.outbox.push({ seq: this.seq, delta: { put: [this.#wire(doc)] } });
  }

  #wire(doc: ServerDoc): Record<string, unknown> {
    return { id: doc.id, h: doc.h, createdAt: doc.createdAt, updatedAt: doc.updatedAt, data: doc.data };
  }

  #sendFrame(seq: number, delta: Record<string, unknown>): void {
    const controller = this.#controller;
    if (controller === null || !this.streamOpen) {
      this.outbox.push({ seq, delta });
      return;
    }
    const q: Record<string, unknown> = {};
    for (const name of this.queryNames) {
      q[name] = delta;
    }
    const payload = JSON.stringify({
      w: { e: 1, n: "n1", s: seq, vv: { n1: seq } },
      sid: "s1",
      q,
    });
    try {
      controller.enqueue(encoder.encode(`event: live\ndata: ${payload}\n\n`));
    } catch {
      this.outbox.push({ seq, delta });
    }
  }

  #openStream(): Response {
    this.streamsOpened++;
    const stream = new ReadableStream<Uint8Array>({
      start: (controller) => {
        this.#controller = controller;
        this.streamOpen = true;
      },
      cancel: () => {
        this.streamOpen = false;
        this.#controller = null;
      },
    });
    const put = [...this.docs.values()].sort((a, b) => a.id.localeCompare(b.id)).map((doc) => this.#wire(doc));
    this.outbox = [];
    this.#sendFrameReset(put);
    return new Response(stream, { status: 200, headers: { "content-type": "text/event-stream" } });
  }

  #sendFrameReset(put: Record<string, unknown>[]): void {
    const controller = this.#controller;
    if (controller === null) {
      return;
    }
    const delta: Record<string, unknown> = { reset: true, put };
    const q: Record<string, unknown> = {};
    for (const name of this.queryNames) {
      q[name] = delta;
    }
    const payload = JSON.stringify({
      w: { e: 1, n: "n1", s: this.seq, vv: { n1: this.seq } },
      sid: "s1",
      q,
    });
    try {
      controller.enqueue(encoder.encode(`event: live\ndata: ${payload}\n\n`));
    } catch {
      this.streamOpen = false;
    }
  }

  async #fetch(input: string, init?: RequestInit): Promise<Response> {
    const url = new URL(input);
    const method = init?.method ?? "GET";
    if (url.pathname.endsWith("/live")) {
      return this.#live(init);
    }
    if (url.pathname.includes("/collections/items/documents")) {
      return this.#write(method, url, init);
    }
    return jsonResponse(404, { code: "not_found", message: "no route in tear harness" });
  }

  async #live(init?: RequestInit): Promise<Response> {
    let queryNames: string[] = ["q1"];
    let resumeNames: string[] = [];
    try {
      const body = JSON.parse(typeof init?.body === "string" ? init.body : "{}") as Record<string, unknown>;
      const queries = body["queries"] as Record<string, unknown> | undefined;
      if (queries !== undefined) {
        queryNames = Object.keys(queries);
      }
      const resume = body["resume"] as Record<string, unknown> | undefined;
      if (resume !== undefined) {
        resumeNames = Object.keys(resume);
      }
    } catch {
      resumeNames = [];
    }
    this.queryNames = queryNames;
    this.streamRequests.push({ hadResume: resumeNames.length > 0, resumeNames, queryNames });
    if (this.#shutdown) {
      return jsonResponse(503, { code: "service_unavailable", message: "shutdown" });
    }
    if (!this.holdStreams) {
      return this.#openStream();
    }
    return new Promise<Response>((resolve, reject) => {
      const signal = init?.signal ?? null;
      const onAbort = (): void => {
        this.#heldStreams = this.#heldStreams.filter((entry) => entry.resolve !== resolve);
        reject(abortError());
      };
      if (signal !== null) {
        if (signal.aborted) {
          reject(abortError());
          return;
        }
        signal.addEventListener("abort", onAbort, { once: true });
      }
      this.#heldStreams.push({
        resolve: (response) => {
          signal?.removeEventListener("abort", onAbort);
          resolve(response);
        },
        open: () => this.#openStream(),
      });
    });
  }

  #write(method: string, url: string, init?: RequestInit): Promise<Response> {
    let body: Record<string, unknown> = {};
    try {
      body = JSON.parse(typeof init?.body === "string" ? init.body : "{}") as Record<string, unknown>;
    } catch {
      body = {};
    }
    const segments = url.pathname.split("/").filter((part) => part !== "");
    const last = segments[segments.length - 1] ?? "";
    const kind = method === "POST" ? "insert" : method === "DELETE" ? "delete" : "update";
    const id = kind === "insert" ? String(body["id"] ?? "") : decodeURIComponent(last);
    let writeRef: PendingWrite | null = null;
    return new Promise<Response>((resolve, reject) => {
      const signal = init?.signal ?? null;
      const onAbort = (): void => {
        this.writes = this.writes.filter((candidate) => candidate !== writeRef);
        reject(abortError());
      };
      if (signal !== null) {
        if (signal.aborted) {
          reject(abortError());
          return;
        }
        signal.addEventListener("abort", onAbort, { once: true });
      }
      const write: PendingWrite = {
        kind,
        id,
        body,
        applied: false,
        doomed: false,
        seq: 0,
        resolve: (response) => {
          signal?.removeEventListener("abort", onAbort);
          resolve(response);
        },
      };
      writeRef = write;
      this.writes.push(write);
    });
  }
}
