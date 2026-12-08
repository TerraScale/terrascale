import { spawnSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { EventSource } from "eventsource";
import PocketBase, { type RecordModel } from "pocketbase";
import { check, makeArticle, now, percentile, round, sleep, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { ensureBinary, freePort, waitFor } from "./docker.ts";
import { makeLargeDoc, mean, RowSink, runCli, runtimeInfo, seqRow, splitEvenly, sum, timed, wallRow, warm, WARMUP_RUNS, withStack } from "./run-competitors.ts";

const PB_VERSION = "0.40.6";
const PB_URL = `https://github.com/pocketbase/pocketbase/releases/download/v${PB_VERSION}/pocketbase_${PB_VERSION}_linux_amd64.zip`;
const PB_SHA256 = "0e1f609158ed945f809f8a02ae012aa0427129c66ebb63c1aee76f2c0309373f";
const IMAGE = "alpine:3.22";
const SU_EMAIL = "bench@example.com";
const SU_PASSWORD = "benchpass123";

(globalThis as { EventSource?: unknown }).EventSource ??= EventSource;

const sha256Hex = (bytes: Uint8Array): string => createHash("sha256").update(bytes).digest("hex");

function pbId(): string {
  const alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
  return Array.from(randomBytes(15), (b) => alphabet[b % alphabet.length] ?? "a").join("");
}

function extractZip(archive: string, destDir: string): void {
  const hasUnzip = spawnSync("unzip", ["-v"], { encoding: "utf8" }).status === 0;
  const res = hasUnzip
    ? spawnSync("unzip", ["-o", "-j", archive, "pocketbase", "-d", destDir], { encoding: "utf8" })
    : spawnSync("python3", ["-I", "-m", "zipfile", "-e", archive, destDir], { encoding: "utf8" });
  if (res.status !== 0) {
    throw new Error(`extract pocketbase failed: ${res.stderr || res.stdout}`);
  }
}

function batchOk(results: ReadonlyArray<{ status: number; body: unknown }>, expected: number, label: string): void {
  check(results.length === expected, `${label}: ${results.length}/${expected} batch results`);
  const bad = results.find((r) => r.status < 200 || r.status >= 300);
  check(bad === undefined, `${label}: batch status ${bad?.status ?? 0} ${JSON.stringify(bad?.body ?? "")}`);
}

export async function runPocketBase(workload: CompWorkload, cacheDir: string): Promise<CompRunnerReport> {
  const startedAt = new Date().toISOString();
  const pbBin = await ensureBinary(cacheDir, "pocketbase", PB_URL, PB_SHA256, extractZip);
  return withStack("pb", async (stack, trackDir) => {
    const dataDir = trackDir(fs.mkdtempSync(path.join(os.tmpdir(), "tsb-pb-")));
    const mounts = ["-v", `${pbBin}:/usr/local/bin/pocketbase:ro`, "-v", `${dataDir}:/pb_data`];
    stack.runOnce([...mounts, IMAGE, "pocketbase", "superuser", "upsert", SU_EMAIL, SU_PASSWORD, "--dir", "/pb_data"]);
    const port = await freePort();
    stack.runDetached("pb", ["-p", `127.0.0.1:${port}:8090`, ...mounts, IMAGE, "pocketbase", "serve", "--http", "0.0.0.0:8090", "--dir", "/pb_data"]);
    const url = `http://127.0.0.1:${port}`;
    try {
      await waitFor("pocketbase health", 60_000, async () => (await fetch(`${url}/api/health`, { signal: AbortSignal.timeout(2000) })).status === 200);
    } catch (error) {
      throw new Error(`${error instanceof Error ? error.message : String(error)}\n${stack.logs("pb")}`);
    }
    const pb = new PocketBase(url);
    pb.autoCancellation(false);
    try {
      return await benchmark(workload, pb, url, startedAt);
    } finally {
      pb.realtime.unsubscribe().catch(() => undefined);
    }
  });
}

async function setupCollections(pb: PocketBase): Promise<void> {
  await pb.collection("_superusers").authWithPassword(SU_EMAIL, SU_PASSWORD);
  await pb.settings.update({ batch: { enabled: true, maxRequests: 1000, timeout: 10, maxBodySize: 0 } });
  const authors = await pb.collections.create({
    name: "authors",
    type: "base",
    fields: [
      { name: "name", type: "text", required: true },
      { name: "email", type: "text", required: true },
      { name: "region", type: "text" },
    ],
    indexes: ["CREATE UNIQUE INDEX idx_authors_email ON authors (email)"],
  });
  await pb.collections.create({
    name: "articles",
    type: "base",
    fields: [
      { name: "title", type: "text", required: true },
      { name: "body", type: "text" },
      { name: "category", type: "text" },
      { name: "score", type: "number" },
      { name: "views", type: "number" },
      { name: "published", type: "bool" },
      { name: "rating", type: "number" },
      { name: "author_id", type: "relation", required: true, collectionId: authors.id, maxSelect: 1, cascadeDelete: false },
    ],
    indexes: ["CREATE INDEX idx_articles_cat_score ON articles (category, score)", "CREATE INDEX idx_articles_author ON articles (author_id)"],
  });
  await pb.collections.create({
    name: "scratch",
    type: "base",
    fields: [
      { name: "kind", type: "text" },
      { name: "owner", type: "text" },
      { name: "step", type: "number" },
      { name: "payload", type: "json", maxSize: 4_000_000 },
    ],
  });
  await pb.collections.create({
    name: "bench_files",
    type: "base",
    fields: [
      { name: "label", type: "text" },
      { name: "file", type: "file", maxSelect: 1, maxSize: 64 * 1024 * 1024 },
    ],
  });
}

async function benchmark(workload: CompWorkload, pb: PocketBase, url: string, startedAt: string): Promise<CompRunnerReport> {
  const w = workload.docs;
  const categories = workload.categories;
  const sink = new RowSink({ server: `pocketbase ${PB_VERSION}`, storage: "sqlite_single_node" });
  console.log(`pocketbase ${PB_VERSION} single node (${IMAGE} + release binary)`);
  await setupCollections(pb);
  const authors = pb.collection("authors");
  const articles = pb.collection("articles");
  const scratch = pb.collection("scratch");
  const files = pb.collection("bench_files");
  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 10; i++) {
    const email = `author-${i}@example.com`;
    authorIds.push((await authors.create({ name: `Author ${i}`, email, region: i % 2 === 0 ? "gru" : "fra" })).id);
    authorEmails.push(email);
  }
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";
  const article = (i: number, category?: string) => makeArticle(i, authorAt(i), categories, category);
  const ids: string[] = [];
  const batchCreate = async (collection: string, docs: ReadonlyArray<Record<string, unknown>>, label: string): Promise<string[]> => {
    const batch = pb.createBatch();
    for (const d of docs) {
      batch.collection(collection).create(d);
    }
    const res = await batch.send();
    batchOk(res, docs.length, label);
    return res.map((r) => String((r.body as { id?: string }).id ?? ""));
  };

  await sink.run("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, (k) => articles.create(article(k, "warmup")));
    const samples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const { value, ms } = await timed(() => articles.create(article(i)));
      samples.push(ms);
      ids.push(value.id);
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs");
  });
  check(ids.length > 0, "doc_insert produced no records");
  const idAt = (i: number): string => ids[i % ids.length] ?? "";

  await sink.run("doc_api", "doc_get_include", async () => {
    await warm(WARMUP_RUNS, (k) => articles.getOne(idAt(k), { expand: "author_id" }));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = idAt(i);
      const { value, ms } = await timed(() => articles.getOne(id, { expand: "author_id" }));
      samples.push(ms);
      check(value.id === id && value.expand?.["author_id"] !== undefined, `expand get ${id}`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads", { include: "expand_relation" });
  });

  await sink.run("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const uniqueSamples: number[] = [];
    const fkSamples: number[] = [];
    const reject = async (fn: () => Promise<unknown>, label: string): Promise<number> => {
      const t0 = now();
      try {
        await fn();
      } catch (error) {
        const status = (error as { status?: number }).status ?? 0;
        check(status === 400, `${label}: expected 400, got ${status}`);
        return now() - t0;
      }
      throw new Error(`${label} was accepted`);
    };
    for (let i = 0; i < runs; i++) {
      uniqueSamples.push(await reject(() => authors.create({ name: `Dup ${i}`, email: authorEmails[i % authorEmails.length] ?? "", region: "gru" }), `dup email ${i}`));
      fkSamples.push(await reject(() => articles.create(makeArticle(i, pbId(), categories, "orphan")), `orphan relation ${i}`));
    }
    return seqRow("doc_api", "doc_constraints", [...uniqueSamples, ...fkSamples], runs * 2, "rejects", {
      uniqueRejects: runs,
      fkRejects: runs,
      uniqueP50Ms: round(percentile([...uniqueSamples].sort((a, b) => a - b), 50), 3),
      fkP50Ms: round(percentile([...fkSamples].sort((a, b) => a - b), 50), 3),
      fk: "relation_field_validation",
    });
  });

  await sink.run("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const docBytes = Buffer.byteLength(JSON.stringify(doc), "utf8");
    const inserted = await timed(() => scratch.create({ kind: "large", owner: "owner-0", payload: doc }));
    const id = inserted.value.id;
    await warm(WARMUP_RUNS, () => scratch.getOne(id));
    const fullSamples: number[] = [];
    const selectSamples: number[] = [];
    let selectBytes = 0;
    for (let r = 0; r < w.largeDocRuns; r++) {
      const full = await timed(() => scratch.getOne(id));
      fullSamples.push(full.ms);
      check((full.value["payload"] as { chunks?: unknown[] }).chunks?.length === (doc["chunks"] as unknown[]).length, `large full read ${r}`);
      const proj = await timed(() => scratch.getOne(id, { fields: "id,kind,owner" }));
      selectSamples.push(proj.ms);
      check(proj.value["owner"] === "owner-0" && !("payload" in proj.value), `projection ${r}`);
      selectBytes = Buffer.byteLength(JSON.stringify(proj.value), "utf8");
    }
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", {
      docBytes,
      selectBytes,
      insertMs: round(inserted.ms, 3),
      selectP50Ms: round(percentile([...selectSamples].sort((a, b) => a - b), 50), 3),
      selectMeanMs: round(mean(selectSamples), 3),
      fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2),
      projection: "fields_param",
    }, docBytes * w.largeDocRuns);
  });

  await sink.run("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const id = pbId();
      const t0 = now();
      await articles.create({ id, ...article(i, "ephemeral") });
      await articles.delete(id);
      return now() - t0;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles", { semantics: "create_then_unconditional_delete" });
  });

  await sink.run("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const perWorker = 4;
    const seeded = await batchCreate("articles", Array.from({ length: shares.length * perWorker }, (_, k) => ({ ...article(40_000 + k, "concurrent"), views: 0 })), "seed concurrent");
    const samples: number[] = [];
    let reads = 0;
    let writes = 0;
    const started = now();
    await Promise.all(
      shares.map(async (share, worker) => {
        const mine = seeded.slice(worker * perWorker, (worker + 1) * perWorker);
        const last = new Map<string, number>(mine.map((id) => [id, 0]));
        for (let j = 0; j < share; j++) {
          const id = mine[Math.floor(j / 2) % mine.length] ?? "";
          const t0 = now();
          if (j % 2 === 0) {
            const rec = await articles.getOne(id);
            samples.push(now() - t0);
            check(rec["views"] === last.get(id), `worker ${worker} read ${String(rec["views"])}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            await articles.update(id, { views: value });
            samples.push(now() - t0);
            last.set(id, value);
            writes++;
          }
        }
      }),
    );
    const wallMs = now() - started;
    return wallRow("doc_api", "doc_concurrent_rw", samples, wallMs, w.concurrentTotal, "ops", { workers: shares.length, reads, writes });
  });

  await sink.run("doc_api", "bulk_insert", async () => {
    const samples: number[] = [];
    for (let b = 0; b < w.bulkBatches; b++) {
      const docs = Array.from({ length: w.bulkBatchSize }, (_, k) => article(10_000 + b * w.bulkBatchSize + k, "bulk"));
      const { ms } = await timed(() => batchCreate("articles", docs, `bulk ${b}`));
      samples.push(ms);
    }
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize, api: "batch_transactional" });
  });

  const bulkFilter = pb.filter("category = {:c}", { c: "bulk" });
  const bulkTotal = w.bulkBatches * w.bulkBatchSize;
  await sink.run("doc_api", "collection_export", async () => {
    const runs = 3;
    const samples: number[] = [];
    let bytes = 0;
    let lines = 0;
    const expected = Math.min(w.exportLimit, bulkTotal);
    for (let r = 0; r < runs; r++) {
      const { value: ndjson, ms } = await timed(async () =>
        (await articles.getFullList({ filter: bulkFilter, batch: 500, skipTotal: true })).slice(0, w.exportLimit).map((d) => JSON.stringify(d)).join("\n"),
      );
      samples.push(ms);
      const n = ndjson.split("\n").filter((l) => l.length > 0).length;
      check(n === expected, `export ${r} returned ${n}`);
      lines += n;
      bytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, lines, "docs", { runs, bytes, mode: "getFullList_paged_client_ndjson" }, bytes);
  });

  await sink.run("doc_api", "schema_evolve", async () => {
    const col = await pb.collections.getOne("articles");
    const added = await timed(() => pb.collections.update("articles", { fields: [...(col.fields as unknown[]), { name: "evo", type: "number", min: 0 }] }));
    const indexed = await timed(() => pb.collections.update("articles", { indexes: [...(added.value.indexes ?? []), "CREATE INDEX idx_articles_evo ON articles (evo, score)"] }));
    const bulk = await articles.getFullList({ filter: bulkFilter, fields: "id", batch: 1000, skipTotal: true });
    const populated = await timed(async () => {
      const batch = pb.createBatch();
      for (const rec of bulk) {
        batch.collection("articles").update(rec.id, { evo: 7 });
      }
      batchOk(await batch.send(), bulk.length, "populate evo");
    });
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value, ms } = await timed(() => articles.getList(1, 50, { filter: "evo = 7 && score >= 0", sort: "-score", skipTotal: true }));
      querySamples.push(ms);
      check(value.items.length === Math.min(50, bulkTotal) && value.items.every((d) => d["evo"] === 7), `evo query ${q}`);
    }
    return seqRow("doc_api", "schema_evolve", [added.ms, indexed.ms], 2, "ddl", {
      addFieldMs: round(added.ms, 3),
      createIndexMs: round(indexed.ms, 3),
      populateMs: round(populated.ms, 3),
      populate: "batch_per_record_update",
      queryMeanMs: round(mean(querySamples), 3),
      docs: bulk.length,
    });
  });

  await sink.run("query_search", "query_filtered_sort", async () => {
    const run = (i: number) =>
      articles.getList(1, w.queryLimit, {
        filter: pb.filter("category = {:c} && score >= {:s}", { c: `cat-${i % categories}`, s: i % 50 }),
        sort: "-score",
        expand: "author_id",
        skipTotal: true,
      });
    await warm(WARMUP_RUNS, (k) => run(k));
    const samples: number[] = [];
    let rows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value, ms } = await timed(() => run(i));
      samples.push(ms);
      rows += value.items.length;
    }
    check(rows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows, include: "expand_relation" });
  });

  await sink.run("query_search", "query_complex_filters", async () => {
    const terms = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"];
    const samples: number[] = [];
    let hits = 0;
    const run = (i: number) => {
      const term = terms[i % terms.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      const filter = pb.filter("(category = {:c0} || category = {:c1} || category = {:c2} || category = {:c3}) && title ~ {:t} && (score >= 500 || views < 25) && published != false", {
        c0: cats[0],
        c1: cats[1],
        c2: cats[2],
        c3: cats[3],
        t: term,
      });
      return { term, cats, promise: articles.getList(1, w.queryLimit, { filter, sort: "-score", skipTotal: true }) };
    };
    await warm(WARMUP_RUNS, (k) => run(k).promise);
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const page = await q.promise;
      samples.push(now() - t0);
      for (const d of page.items) {
        const ok =
          q.cats.includes(String(d["category"])) &&
          String(d["title"]).toLowerCase().includes(q.term.toLowerCase()) &&
          (Number(d["score"]) >= 500 || Number(d["views"] ?? 0) < 25) &&
          d["published"] !== false;
        check(ok, `complex ${i} returned non-matching ${d.id}`);
      }
      hits += page.items.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits });
  });

  await sink.run("query_search", "query_cursor_stream", async () => {
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    let after = "";
    const started = now();
    for (;;) {
      const t0 = now();
      const page = await articles.getList(1, w.cursorPageSize, { filter: pb.filter("category = 'bulk' && id > {:a}", { a: after }), sort: "id", skipTotal: true });
      samples.push(now() - t0);
      if (page.items.length === 0) {
        break;
      }
      seen += page.items.length;
      pages++;
      after = page.items[page.items.length - 1]?.id ?? "";
      if (page.items.length < w.cursorPageSize) {
        break;
      }
    }
    const wallMs = now() - started;
    check(seen === bulkTotal, `cursor saw ${seen}, expected ${bulkTotal}`);
    return wallRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize, mode: "keyset_filter_on_id" });
  });

  await sink.run("transactions", "tx_multi_collection", async () => {
    const total = w.txCount + WARMUP_RUNS;
    const scratchIds = await batchCreate("scratch", Array.from({ length: total }, (_, i) => ({ step: i })), "tx scratch seed");
    const runTx = async (i: number): Promise<number> => {
      const authorId = pbId();
      const batch = pb.createBatch();
      batch.collection("authors").upsert({ id: authorId, name: `Tx Author ${i}`, email: `tx-${i}@example.com`, region: "gru" });
      batch.collection("articles").create(makeArticle(30_000 + i, authorId, categories, "tx"));
      batch.collection("articles").update(idAt(i), { views: 9000 + i });
      batch.collection("scratch").delete(scratchIds[i] ?? "");
      const { value, ms } = await timed(() => batch.send());
      batchOk(value, 4, `tx ${i}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
    const samples: number[] = [];
    for (let i = 0; i < w.txCount; i++) {
      samples.push(await runTx(i));
    }
    return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, txMs: round(sum(samples), 2), mode: "batch_api_single_request" });
  });

  await sink.run("realtime", "sse_change_stream", async () => {
    const rt = workload.realtime;
    const category = `sse_${pbId()}`;
    const issued = new Map<string, number>();
    const received = new Map<string, number>();
    const unsubscribe = await articles.subscribe("*", (e) => {
      if (e.action === "create" && e.record["category"] === category) {
        const key = String(e.record["title"]);
        if (issued.has(key) && !received.has(key)) {
          received.set(key, now());
        }
      }
    });
    try {
      const started = now();
      for (let i = 0; i < rt.sseEvents; i++) {
        const doc = { ...article(i, category), title: `sse ${category} ${i}` };
        issued.set(doc.title, now());
        await articles.create(doc);
      }
      const deadline = Date.now() + rt.timeoutMs;
      while (received.size < rt.sseEvents) {
        check(Date.now() < deadline, `SSE stalled at ${received.size}/${rt.sseEvents}`);
        await sleep(2);
      }
      const samples = [...received].map(([k, t]) => t - (issued.get(k) ?? t));
      return wallRow("realtime", "sse_change_stream", samples, Math.max(...received.values()) - started, rt.sseEvents, "events", { transport: "sse_realtime" });
    } finally {
      await unsubscribe().catch(() => undefined);
    }
  });

  const s = workload.storage;
  const backupKeys: string[] = [];
  await sink.run("backups", "backup_create", async () => {
    for (let start = 0; start < s.backupDocs; start += 500) {
      await batchCreate("scratch", Array.from({ length: Math.min(500, s.backupDocs - start) }, (_, k) => ({ kind: "backup", step: start + k })), "backup seed");
    }
    const samples: number[] = [];
    let totalBytes = 0;
    for (let r = 0; r < s.backupRuns; r++) {
      const key = `bench_${r}_${pbId()}.zip`;
      const { ms } = await timed(() => pb.backups.create(key));
      samples.push(ms);
      backupKeys.push(key);
    }
    const listed = await pb.backups.getFullList();
    for (const key of backupKeys) {
      const info = listed.find((b) => b.key === key);
      check(info !== undefined && info.size > 0, `backup ${key} missing from list`);
      totalBytes += info?.size ?? 0;
    }
    return seqRow("backups", "backup_create", samples, s.backupRuns, "backups", { docs: s.backupDocs, compressedBytes: totalBytes, format: "zip_of_pb_data" }, totalBytes);
  });

  await sink.run("backups", "backup_download", async () => {
    check(backupKeys.length > 0, "no backups to download");
    const listed = await pb.backups.getFullList();
    const samples: number[] = [];
    let totalBytes = 0;
    for (const key of backupKeys) {
      const t0 = now();
      const token = await pb.files.getToken();
      const res = await fetch(pb.backups.getDownloadURL(token, key));
      const bytes = new Uint8Array(await res.arrayBuffer());
      samples.push(now() - t0);
      check(res.status === 200 && bytes.byteLength === listed.find((b) => b.key === key)?.size && bytes[0] === 0x50 && bytes[1] === 0x4b, `backup download ${key}`);
      totalBytes += bytes.byteLength;
    }
    return seqRow("backups", "backup_download", samples, backupKeys.length, "downloads", { bytes: totalBytes, verified: "size+zip_magic" }, totalBytes);
  });

  const smallPayload = new Uint8Array(randomBytes(s.filesSmallBytes));
  const largePayload = new Uint8Array(randomBytes(s.filesLargeBytes));
  const smallRecs: RecordModel[] = [];
  const largeRecs: RecordModel[] = [];
  const upload = (payload: Uint8Array<ArrayBuffer>, name: string) => files.create({ label: name, file: new File([payload], name, { type: "application/octet-stream" }) });
  const fileUrl = async (rec: RecordModel): Promise<string> => pb.files.getURL(rec, String(rec["file"]), { token: await pb.files.getToken() });

  await sink.run("files", "files_upload_small", async () => {
    await warm(2, (k) => upload(smallPayload, `warm-${k}.bin`));
    const samples: number[] = [];
    for (let i = 0; i < s.filesSmallCount; i++) {
      const { value, ms } = await timed(() => upload(smallPayload, `obj-${i}.bin`));
      samples.push(ms);
      check(String(value["file"]).length > 0, `small upload ${i}`);
      smallRecs.push(value);
    }
    return seqRow("files", "files_upload_small", samples, s.filesSmallCount, "uploads", { bytesEach: s.filesSmallBytes, api: "multipart_record_create" }, s.filesSmallCount * s.filesSmallBytes);
  });

  await sink.run("files", "files_download_small", async () => {
    const hash = sha256Hex(smallPayload);
    const samples: number[] = [];
    let total = 0;
    for (const rec of smallRecs) {
      const target = await fileUrl(rec);
      const t0 = now();
      const bytes = new Uint8Array(await (await fetch(target)).arrayBuffer());
      samples.push(now() - t0);
      check(bytes.byteLength === s.filesSmallBytes && sha256Hex(bytes) === hash, `small download ${rec.id}`);
      total += bytes.byteLength;
    }
    return seqRow("files", "files_download_small", samples, smallRecs.length, "downloads", { bytesEach: s.filesSmallBytes, tokenFetch: "untimed" }, total);
  });

  await sink.run("files", "files_upload_large", async () => {
    const samples: number[] = [];
    for (let i = 0; i < s.filesLargeCount; i++) {
      const { value, ms } = await timed(() => upload(largePayload, `blob-${i}.bin`));
      samples.push(ms);
      largeRecs.push(value);
    }
    return seqRow("files", "files_upload_large", samples, s.filesLargeCount, "uploads", { bytesEach: s.filesLargeBytes }, s.filesLargeCount * s.filesLargeBytes);
  });

  await sink.run("files", "files_download_stream", async () => {
    const hash = sha256Hex(largePayload);
    const samples: number[] = [];
    let total = 0;
    let chunksTotal = 0;
    for (const rec of largeRecs) {
      const target = await fileUrl(rec);
      const chunks: Uint8Array[] = [];
      const t0 = now();
      const res = await fetch(target);
      const reader = res.body?.getReader();
      check(reader !== undefined, `download ${rec.id} has no body`);
      for (;;) {
        const next = await (reader as ReadableStreamDefaultReader<Uint8Array>).read();
        if (next.done) {
          break;
        }
        chunks.push(next.value);
      }
      samples.push(now() - t0);
      const bytes = Buffer.concat(chunks);
      check(bytes.byteLength === s.filesLargeBytes && sha256Hex(bytes) === hash, `stream download ${rec.id}`);
      total += bytes.byteLength;
      chunksTotal += chunks.length;
    }
    return seqRow("files", "files_download_stream", samples, largeRecs.length, "downloads", {
      bytesEach: s.filesLargeBytes,
      chunksPerDownload: round(chunksTotal / Math.max(largeRecs.length, 1), 1),
      tokenFetch: "untimed",
    }, total);
  });

  await sink.run("platform", "auth_login", async () => {
    const email = "user-bench@example.com";
    const password = "userpass12345";
    await pb.collection("users").create({ email, password, passwordConfirm: password, verified: true });
    const anon = new PocketBase(url);
    anon.autoCancellation(false);
    const count = workload.platform.logins;
    const samples: number[] = [];
    const started = now();
    for (let i = 0; i < count; i++) {
      const t0 = now();
      const res = await anon.collection("users").authWithPassword(email, password);
      samples.push(now() - t0);
      check(res.token.length > 0, `login ${i}`);
      anon.authStore.clear();
    }
    return wallRow("platform", "auth_login", samples, now() - started, count, "logins", { collection: "users", hash: "bcrypt" });
  });

  sink.skip("doc_api", "doc_update_cas", "no compare-and-swap precondition on record update");
  sink.skip("doc_api", "doc_cas_contention", "no compare-and-swap precondition on record update");
  sink.skip("doc_api", "bulk_update", "no filter-based bulk update (batch API is per-record)");
  sink.skip("doc_api", "bulk_delete", "no filter-based bulk delete (batch API is per-record)");
  sink.skip("query_search", "search_bm25", "no full-text search API (LIKE filters only)");
  sink.skip("query_search", "aggregate_groupby", "no aggregation / group-by API");
  sink.skip("replication", "repl_causal_read", "single-node SQLite; no replication");
  sink.skip("storage", "tiering_evict", "no native cold-tier eviction");

  return { sdk: "pocketbase", runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: sink.rows };
}

if (import.meta.main) {
  runCli(["--competitors", "pocketbase", ...process.argv.slice(2)], { pocketbase: runPocketBase });
}
