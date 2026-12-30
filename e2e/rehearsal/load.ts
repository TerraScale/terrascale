import { createHash, randomBytes } from "node:crypto";
import path from "node:path";
import type { DatabaseSync } from "node:sqlite";
import { arr, obj } from "../src/assert.ts";
import type { HttpClient, HttpResponse } from "../src/http.ts";
import { databaseFiles, openToRead } from "./compare.ts";
import { delay, type Fleet } from "./fleet.ts";
import type { SceneState } from "./scene.ts";

type DocumentState = { readonly database: string; readonly server: string; readonly at: number; readonly value: number | "deleted"; readonly tried: readonly (number | "deleted")[] };
type Sent = { readonly database: string; readonly server: string; readonly at: number; acked: number | undefined; ackTried: boolean };
export type Lost = { readonly documents: readonly { readonly id: string; readonly server: string; readonly ageMs: number; readonly database: string }[]; readonly checked: number; readonly messages: number; readonly messagesChecked: number; readonly again: number; readonly files: number; readonly filesChecked: number; readonly notes: readonly string[] };

const one = (db: DatabaseSync | undefined, table: string, sql: string, id: string): unknown =>
  db?.prepare("SELECT 1 FROM sqlite_master WHERE name = ?").get(table) == null ? undefined : (db.prepare(sql).get(id) ?? undefined);

const short = (database: string): string => database.slice(29);

export class Load {
  readonly documents = new Map<string, DocumentState>();
  readonly messages = new Map<string, Sent>();
  readonly files = new Map<string, { readonly sha: string; readonly server: string; readonly at: number }>();
  readonly errors: Record<string, number> = {};
  readonly redelivered: string[] = [];
  readonly #early = new Map<string, number>();
  readonly #handed = new Set<string>();
  readonly #fleet: Fleet;
  readonly #scene: SceneState;
  readonly #paused = new Set<string>();
  readonly #loops: Promise<void>[] = [];
  #running = true;
  #held = false;
  #count = 0;

  constructor(fleet: Fleet, scene: SceneState) {
    this.#fleet = fleet;
    this.#scene = scene;
  }

  start(servers: readonly string[], paceMs = Number(process.env["TS_REHEARSAL_PACE"] ?? 150)): void {
    const databases = Object.entries(this.#scene.databases).filter(([, each]) => !each.kind.startsWith("cold") && !each.kind.startsWith("tenant") && each.kind !== "large");
    for (const server of servers) {
      const region = server.split("-")[0] ?? "";
      const near = databases.filter(([, each]) => each.regions.includes(region)).map(([key]) => key);
      for (let w = 0; w < 3; w++) this.#loops.push(this.#write(server, near, w, paceMs));
      this.#loops.push(this.#queue(server), this.#upload(server));
    }
  }

  hold(on: boolean): void { this.#held = on; }

  pause(server: string): void { this.#paused.add(server); }

  async stop(): Promise<void> {
    this.#running = false;
    await Promise.all(this.#loops);
  }

  note(kind: string, answer: HttpResponse | unknown): void {
    const text = typeof answer === "object" && answer !== null && "status" in answer
      ? `${String(answer.status)} ${/"code":"([a-z_]+)"/.exec((answer as HttpResponse).text)?.[1] ?? ""}`
      : answer instanceof Error ? String((answer as { code?: unknown }).code ?? (answer.cause as { code?: unknown } | undefined)?.code ?? answer.name).replace(/^23$/, "timeout") : String(answer);
    const key = `${kind} ${text}`;
    this.errors[key] = (this.errors[key] ?? 0) + 1;
  }

  async #each(server: string, body: (http: HttpClient) => Promise<void>, pace: number): Promise<void> {
    while (this.#running && !this.#paused.has(server)) {
      if (this.#held) {
        await delay(100);
        continue;
      }
      try {
        await body(this.#fleet.http(server));
      } catch (error) {
        this.note(server, error);
        await delay(150);
      }
      await delay(pace);
    }
  }

  #write(server: string, databases: readonly string[], worker: number, pace: number): Promise<void> {
    let turn = worker * 7;
    const mine: string[] = [];
    return this.#each(server, async (http) => {
      const database = databases[turn++ % databases.length] ?? "";
      const { project, token } = this.#scene.databases[database]!;
      const base = `/projects/${project}/databases/${short(database)}/collections/items/documents`;
      const n = ++this.#count;
      const old = turn % 4 === 0 ? mine[turn % Math.max(1, mine.length)] : undefined;
      const known = old === undefined ? undefined : this.documents.get(old);
      if (old !== undefined && known !== undefined && known.value !== "deleted") {
        const remove = turn % 12 === 0;
        const place = this.#scene.databases[known.database]!;
        const url = `/projects/${place.project}/databases/${short(known.database)}/collections/items/documents/${old}`;
        this.documents.set(old, { ...known, tried: [...known.tried, remove ? "deleted" : n] });
        const answer = remove ? await http.delete(url, { token: place.token }) : await http.send("PATCH", url, { token: place.token, json: { n } });
        if (answer.status < 300) this.documents.set(old, { database: known.database, server, at: Date.now(), value: remove ? "deleted" : n, tried: [] });
        else this.note(server, answer);
        return;
      }
      const id = `load-${server}-${n}`;
      const answer = await http.post(base, { id, n }, { token });
      if (answer.status === 201) {
        this.documents.set(id, { database, server, at: Date.now(), value: n, tried: [] });
        mine.push(id);
      } else this.note(server, answer);
    }, pace);
  }

  #queue(server: string): Promise<void> {
    const databases = Object.keys(this.#scene.databases).filter((key) => /_(all4|all2|onlyfra)$/.test(key) && this.#scene.databases[key]?.regions.includes(server.split("-")[0] ?? ""));
    let turn = 0;
    return this.#each(server, async (http) => {
      const database = databases[turn++ % databases.length] ?? "";
      const { project, token } = this.#scene.databases[database]!;
      const queue = `/projects/${project}/databases/${short(database)}/queues/flow`;
      const sent = await http.post(`${queue}/send`, { body: { from: server, n: ++this.#count } }, { token });
      if (sent.status !== 200) return this.note(`${server} queue`, sent);
      const made = String(obj(sent.body, "sent")["id"]);
      this.messages.set(made, { database, server, at: Date.now(), acked: this.#early.get(made), ackTried: this.#early.has(made) });
      if (turn % 2 === 0) return;
      const got = await http.post(`${queue}/receive`, { limit: 1 }, { token });
      if (got.status !== 200) return this.note(`${server} queue`, got);
      for (const message of arr(obj(got.body, "received")["messages"], "messages").map((each) => obj(each, "message"))) {
        const id = String(message["id"]);
        this.#handed.add(id);
        const known = this.messages.get(id);
        if (known?.acked !== undefined) this.redelivered.push(id);
        if (known !== undefined) known.ackTried = true;
        const acked = await http.post(`${queue}/ack`, { id, lease: message["lease"] }, { token });
        if (acked.status === 200) {
          const now = this.messages.get(id);
          if (now === undefined) this.#early.set(id, Date.now());
          else now.acked = Date.now();
        }
        else this.note(`${server} ack`, acked);
      }
    }, 250);
  }

  #upload(server: string): Promise<void> {
    const customer = this.#scene.customers[1]!;
    return this.#each(server, async (http) => {
      const name = `load-${server}-${++this.#count}.bin`;
      const body = randomBytes(30_000);
      const answer = await http.send("PUT", `/projects/${customer.project}/buckets/photos/objects/${name}`, { token: customer.token, body });
      if (answer.status < 300) this.files.set(name, { sha: createHash("sha256").update(body).digest("hex"), server, at: Date.now() });
      else this.note(`${server} file`, answer);
    }, 1_000);
  }

  async lost(from: string, against: number): Promise<Lost> {
    const region = from.split("-")[0] ?? "";
    const files = databaseFiles(path.join(this.#fleet.dir, from));
    const open = new Map<string, DatabaseSync | undefined>();
    const at = (database: string): DatabaseSync | undefined => {
      if (!open.has(database)) open.set(database, files.has(database) ? openToRead(files.get(database) ?? "") : undefined);
      return open.get(database);
    };
    const documents: Lost["documents"][number][] = [];
    const notes: string[] = [];
    let [checked, messages, messagesChecked, filesLost] = [0, 0, 0, 0];
    for (const [id, state] of this.documents) {
      if (this.#scene.databases[state.database]?.regions.includes(region) !== true) continue;
      checked++;
      const row = one(at(state.database), "col_items", "SELECT _data FROM col_items WHERE id = ?", id) as { _data: string } | undefined;
      const value = row === undefined ? "deleted" : (JSON.parse(row._data) as { n: number }).n;
      if (value !== state.value && !state.tried.includes(value)) documents.push({ id, server: state.server, ageMs: against - state.at, database: short(state.database) });
    }
    for (const [id, sent] of this.messages) {
      if (this.#scene.databases[sent.database]?.regions.includes(region) !== true) continue;
      messagesChecked++;
      const here = one(at(sent.database), "_ts_jobs", "SELECT 1 FROM _ts_jobs WHERE queue = 'flow' AND id = ?", id) !== undefined;
      if (!here && !sent.ackTried && !this.#handed.has(id)) { messages++; notes.push(`message by ${sent.server} in ${short(sent.database)}, ${against - sent.at} ms before`); }
      if (here && sent.acked !== undefined) this.redelivered.push(`${id} is here again although it was finished`);
    }
    for (const db of open.values()) db?.close();
    const customer = this.#scene.customers[1]!;
    for (const [name, file] of this.files) {
      const answer = await this.#fleet.http(from).binary(`/projects/${customer.project}/buckets/photos/objects/${name}`, customer.token).catch(() => undefined);
      if (answer?.status !== 200 || createHash("sha256").update(answer.bytes).digest("hex") !== file.sha) { filesLost++; notes.push(`file ${name}, ${against - file.at} ms before, answer ${answer?.status ?? "none"}`); }
    }
    return { documents, checked, messages, messagesChecked, again: this.redelivered.length, files: filesLost, filesChecked: this.files.size, notes };
  }
}
