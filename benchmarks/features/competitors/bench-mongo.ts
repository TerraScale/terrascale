import { MongoClient, MongoServerError, ObjectId, type ClientSession, type Collection, type Document } from "mongodb";
import { check, makeArticle, now, percentile, round, sleep, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { freePort, waitFor } from "./docker.ts";
import { makeLargeDoc, mean, RowSink, runCli, runtimeInfo, seqRow, splitEvenly, sum, timed, wallRow, warm, WARMUP_RUNS, withStack } from "./run-competitors.ts";

const IMAGE = "mongo:8";

async function hello(port: number): Promise<Document> {
  const client = new MongoClient(`mongodb://127.0.0.1:${port}/?directConnection=true`, { serverSelectionTimeoutMS: 2000, connectTimeoutMS: 2000 });
  try {
    await client.connect();
    return await client.db("admin").command({ hello: 1 });
  } finally {
    await client.close().catch(() => undefined);
  }
}

function escapeRegex(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

async function waitUntil(cond: () => boolean, timeoutMs: number, label: () => string): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!cond()) {
    if (Date.now() > deadline) {
      throw new Error(label());
    }
    await sleep(2);
  }
}

export async function runMongo(workload: CompWorkload, _cacheDir: string): Promise<CompRunnerReport> {
  const startedAt = new Date().toISOString();
  return withStack("mongo", async (stack) => {
    const pPort = await freePort();
    const sPort = await freePort();
    const node = (suffix: string, port: number): string =>
      stack.runDetached(suffix, [
        "-p", `127.0.0.1:${port}:27017`,
        "--tmpfs", "/data/db:rw,size=1g",
        "--tmpfs", "/data/configdb:rw,size=64m",
        IMAGE, "mongod", "--replSet", "rs0", "--bind_ip_all", "--quiet",
      ]);
    const m1 = node("mongo1", pPort);
    const m2 = node("mongo2", sPort);
    try {
      await waitFor("mongo1 ping", 90_000, async () => (await hello(pPort))["ok"] === 1);
      await waitFor("mongo2 ping", 90_000, async () => (await hello(sPort))["ok"] === 1);
      const config = { _id: "rs0", members: [{ _id: 0, host: `${m1}:27017`, priority: 2 }, { _id: 1, host: `${m2}:27017`, priority: 1 }] };
      stack.runOnce([IMAGE, "mongosh", "--host", `${m1}:27017`, "--quiet", "--eval", `JSON.stringify(rs.initiate(${JSON.stringify(config)}))`]);
      await waitFor("mongo1 writable primary", 90_000, async () => (await hello(pPort))["isWritablePrimary"] === true);
      await waitFor("mongo2 secondary", 90_000, async () => (await hello(sPort))["secondary"] === true);
    } catch (error) {
      throw new Error(`${error instanceof Error ? error.message : String(error)}\nmongo1: ${stack.logs("mongo1")}\nmongo2: ${stack.logs("mongo2")}`);
    }
    const primary = new MongoClient(`mongodb://127.0.0.1:${pPort}/?directConnection=true`);
    const secondary = new MongoClient(`mongodb://127.0.0.1:${sPort}/?directConnection=true&readPreference=secondaryPreferred`);
    await primary.connect();
    await secondary.connect();
    try {
      return await benchmark(workload, primary, secondary, startedAt);
    } finally {
      await secondary.close().catch(() => undefined);
      await primary.close().catch(() => undefined);
    }
  });
}

async function benchmark(workload: CompWorkload, primary: MongoClient, secondary: MongoClient, startedAt: string): Promise<CompRunnerReport> {
  const w = workload.docs;
  const categories = workload.categories;
  const db = primary.db("bench");
  const info = await primary.db("admin").command({ buildInfo: 1 });
  const version = String(info["version"] ?? "unknown");
  const sink = new RowSink({ server: `mongodb ${version}`, topology: "replset_2_nodes", writeConcern: "majority_2_of_2" });
  console.log(`mongodb ${version} replica set rs0 (2 members, ${IMAGE})`);
  const authors: Collection<Document> = db.collection("authors");
  const articles: Collection<Document> = db.collection("articles");
  const scratch: Collection<Document> = db.collection("scratch");
  const orders: Collection<Document> = db.collection("repl_orders");
  await authors.createIndex({ email: 1 }, { unique: true });
  await articles.createIndex({ category: 1, score: -1 });
  await articles.createIndex({ author_id: 1 });
  await articles.createIndex({ title: "text", body: "text" });
  await db.createCollection("scratch");
  await db.createCollection("repl_orders");
  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 10; i++) {
    const id = `author_${i}`;
    const email = `author-${i}@example.com`;
    await authors.insertOne({ _id: id as unknown as ObjectId, name: `Author ${i}`, email, region: i % 2 === 0 ? "gru" : "fra" });
    authorIds.push(id);
    authorEmails.push(email);
  }
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";
  const article = (i: number, category?: string): Document => ({ ...makeArticle(i, authorAt(i), categories, category), v: 1 });
  const ids: ObjectId[] = [];

  await sink.run("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, (k) => articles.insertOne(article(k, "warmup")));
    const samples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const { value, ms } = await timed(() => articles.insertOne(article(i)));
      samples.push(ms);
      ids.push(value.insertedId as ObjectId);
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs");
  });
  check(ids.length > 0, "doc_insert produced no documents");
  const idAt = (i: number): ObjectId => ids[i % ids.length] ?? new ObjectId();

  const getInclude = (id: ObjectId) =>
    articles
      .aggregate([{ $match: { _id: id } }, { $lookup: { from: "authors", localField: "author_id", foreignField: "_id", as: "author" } }, { $unwind: "$author" }])
      .toArray();
  await sink.run("doc_api", "doc_get_include", async () => {
    await warm(WARMUP_RUNS, (k) => getInclude(idAt(k)));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = idAt(i);
      const { value, ms } = await timed(() => getInclude(id));
      samples.push(ms);
      check(value.length === 1 && (value[0]?.["_id"] as ObjectId).equals(id) && value[0]?.["author"] !== undefined, `lookup get ${id.toHexString()}`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads", { include: "aggregate_lookup" });
  });

  await sink.run("doc_api", "doc_update_cas", async () => {
    const casUpdate = async (i: number): Promise<number> => {
      const id = idAt(i);
      const current = await articles.findOne({ _id: id }, { projection: { v: 1 } });
      check(current !== null, `cas read ${id.toHexString()}`);
      const { value, ms } = await timed(() => articles.updateOne({ _id: id, v: current?.["v"] }, { $set: { views: 1000 + i }, $unset: { rating: "" }, $inc: { v: 1 } }));
      check(value.modifiedCount === 1, `cas update ${id.toHexString()}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => casUpdate(w.updateCas + k));
    const samples: number[] = [];
    for (let i = 0; i < w.updateCas; i++) {
      samples.push(await casUpdate(i));
    }
    const probe = await articles.findOne({ _id: idAt(0) });
    check(probe !== null && probe["rating"] === undefined && probe["views"] === 1000, "cas update result");
    return seqRow("doc_api", "doc_update_cas", samples, w.updateCas, "updates", { cas: "version_field_filter" });
  });

  await sink.run("doc_api", "doc_cas_contention", async () => {
    const counterId = (await scratch.insertOne({ kind: "counter", counter: 0, v: 1 })).insertedId;
    const shares = splitEvenly(w.casContentionOps, w.casContentionWorkers);
    const samples: number[] = [];
    let retries = 0;
    const started = now();
    await Promise.all(
      shares.map(async (share, worker) => {
        for (let j = 0; j < share; j++) {
          const t0 = now();
          for (let attempt = 0; ; attempt++) {
            check(attempt < 500, `worker ${worker} exhausted CAS retries`);
            const cur = await scratch.findOne({ _id: counterId });
            const res = await scratch.updateOne({ _id: counterId, v: cur?.["v"] }, { $set: { counter: Number(cur?.["counter"] ?? 0) + 1 }, $inc: { v: 1 } });
            if (res.modifiedCount === 1) {
              break;
            }
            retries++;
          }
          samples.push(now() - t0);
        }
      }),
    );
    const wallMs = now() - started;
    const final = Number((await scratch.findOne({ _id: counterId }))?.["counter"] ?? -1);
    check(final === w.casContentionOps, `counter final ${final}, expected ${w.casContentionOps}`);
    return wallRow("doc_api", "doc_cas_contention", samples, wallMs, w.casContentionOps, "increments", { workers: shares.length, retries, finalValue: final });
  });

  await sink.run("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const samples: number[] = [];
    for (let i = 0; i < runs; i++) {
      const t0 = now();
      try {
        await authors.insertOne({ name: `Dup ${i}`, email: authorEmails[i % authorEmails.length] ?? "", region: "gru" });
      } catch (error) {
        samples.push(now() - t0);
        check(error instanceof MongoServerError && error.code === 11000, `dup email ${i}: ${String(error)}`);
        continue;
      }
      throw new Error(`dup email ${i} was accepted`);
    }
    return seqRow("doc_api", "doc_constraints", samples, runs, "rejects", {
      uniqueRejects: runs,
      fkRejects: 0,
      uniqueP50Ms: round(percentile([...samples].sort((a, b) => a - b), 50), 3),
      fk: "unsupported_no_foreign_keys",
    });
  });

  await sink.run("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const docBytes = Buffer.byteLength(JSON.stringify(doc), "utf8");
    const inserted = await timed(() => scratch.insertOne({ ...doc }));
    const id = inserted.value.insertedId;
    await warm(WARMUP_RUNS, () => scratch.findOne({ _id: id }));
    const fullSamples: number[] = [];
    const selectSamples: number[] = [];
    let selectBytes = 0;
    for (let r = 0; r < w.largeDocRuns; r++) {
      const full = await timed(() => scratch.findOne({ _id: id }));
      fullSamples.push(full.ms);
      check(Array.isArray(full.value?.["chunks"]) && (full.value?.["chunks"] as unknown[]).length === (doc["chunks"] as unknown[]).length, `large full read ${r}`);
      const proj = await timed(() => scratch.findOne({ _id: id }, { projection: { _id: 0, kind: 1, owner: 1 } }));
      selectSamples.push(proj.ms);
      check(proj.value?.["owner"] === "owner-0" && !("chunks" in (proj.value ?? {})), `projection ${r}`);
      selectBytes = Buffer.byteLength(JSON.stringify(proj.value), "utf8");
    }
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", {
      docBytes,
      selectBytes,
      insertMs: round(inserted.ms, 3),
      selectP50Ms: round(percentile([...selectSamples].sort((a, b) => a - b), 50), 3),
      selectMeanMs: round(mean(selectSamples), 3),
      fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2),
    }, docBytes * w.largeDocRuns);
  });

  await sink.run("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const id = `upsert_${i}` as unknown as ObjectId;
      const t0 = now();
      const up = await articles.replaceOne({ _id: id }, article(i, "ephemeral"), { upsert: true });
      const del = await articles.deleteOne({ _id: id, v: 1 });
      check(up.upsertedCount + up.modifiedCount === 1 && del.deletedCount === 1, `upsert/delete ${i}`);
      return now() - t0;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles", { semantics: "replaceOne_upsert+cas_delete" });
  });

  await sink.run("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const perWorker = 4;
    const seeded = await articles.insertMany(Array.from({ length: shares.length * perWorker }, (_, k) => ({ ...article(40_000 + k, "concurrent"), views: 0 })));
    const seededIds = Object.values(seeded.insertedIds) as ObjectId[];
    const samples: number[] = [];
    let reads = 0;
    let writes = 0;
    const started = now();
    await Promise.all(
      shares.map(async (share, worker) => {
        const mine = seededIds.slice(worker * perWorker, (worker + 1) * perWorker);
        const last = new Map<string, number>(mine.map((id) => [id.toHexString(), 0]));
        for (let j = 0; j < share; j++) {
          const id = mine[Math.floor(j / 2) % mine.length] ?? new ObjectId();
          const t0 = now();
          if (j % 2 === 0) {
            const doc = await articles.findOne({ _id: id });
            samples.push(now() - t0);
            check(doc?.["views"] === last.get(id.toHexString()), `worker ${worker} read ${String(doc?.["views"])}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            await articles.updateOne({ _id: id }, { $set: { views: value }, $inc: { v: 1 } });
            samples.push(now() - t0);
            last.set(id.toHexString(), value);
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
      const { value, ms } = await timed(() => articles.insertMany(docs));
      samples.push(ms);
      check(value.insertedCount === w.bulkBatchSize, `insertMany ${b}`);
    }
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize, api: "insertMany" });
  });

  const bulkRounds = 3;
  const seedBulk = (category: string, offset: number) => articles.insertMany(Array.from({ length: w.bulkUpdateDeleteCount }, (_, k) => article(offset + k, category)));
  await sink.run("doc_api", "bulk_update", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_upd_${r}`;
      await seedBulk(category, 20_000 + r * 1000);
      const { value, ms } = await timed(() => articles.updateMany({ category }, { $set: { views: 777 + r }, $inc: { v: 1 } }));
      samples.push(ms);
      check(value.modifiedCount === w.bulkUpdateDeleteCount, `updateMany ${r} modified ${value.modifiedCount}`);
      await articles.deleteMany({ category });
    }
    return seqRow("doc_api", "bulk_update", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });
  await sink.run("doc_api", "bulk_delete", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_del_${r}`;
      await seedBulk(category, 25_000 + r * 1000);
      const { value, ms } = await timed(() => articles.deleteMany({ category }));
      samples.push(ms);
      check(value.deletedCount === w.bulkUpdateDeleteCount, `deleteMany ${r} deleted ${value.deletedCount}`);
    }
    return seqRow("doc_api", "bulk_delete", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });

  await sink.run("doc_api", "collection_export", async () => {
    const runs = 3;
    const samples: number[] = [];
    let bytes = 0;
    let lines = 0;
    const expected = Math.min(w.exportLimit, w.bulkBatches * w.bulkBatchSize);
    for (let r = 0; r < runs; r++) {
      const { value: ndjson, ms } = await timed(async () => (await articles.find({ category: "bulk" }).limit(w.exportLimit).toArray()).map((d) => JSON.stringify(d)).join("\n"));
      samples.push(ms);
      const n = ndjson.split("\n").filter((l) => l.length > 0).length;
      check(n === expected, `export ${r} returned ${n}`);
      lines += n;
      bytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, lines, "docs", { runs, bytes, mode: "find_toArray_client_ndjson" }, bytes);
  });

  await sink.run("doc_api", "schema_evolve", async () => {
    const indexed = await timed(() => articles.createIndex({ evo: 1, score: -1 }, { name: "idx_evo" }));
    const populated = await timed(() => articles.updateMany({ category: "bulk" }, { $set: { evo: 7 } }));
    const expected = w.bulkBatches * w.bulkBatchSize;
    check(populated.value.modifiedCount === expected, `populate modified ${populated.value.modifiedCount}`);
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value, ms } = await timed(() => articles.find({ evo: 7, score: { $gte: 0 } }).sort({ score: -1 }).limit(50).toArray());
      querySamples.push(ms);
      check(value.length === Math.min(50, expected) && value.every((d) => d["evo"] === 7), `evo query ${q}`);
    }
    return seqRow("doc_api", "schema_evolve", [indexed.ms], 1, "ddl", {
      addField: "schemaless_noop",
      createIndexMs: round(indexed.ms, 3),
      populateMs: round(populated.ms, 3),
      queryMeanMs: round(mean(querySamples), 3),
      docs: expected,
    });
  });

  await sink.run("query_search", "query_filtered_sort", async () => {
    const run = (i: number) =>
      articles
        .aggregate([
          { $match: { category: `cat-${i % categories}`, score: { $gte: i % 50 } } },
          { $sort: { score: -1 } },
          { $limit: w.queryLimit },
          { $lookup: { from: "authors", localField: "author_id", foreignField: "_id", as: "author" } },
          { $unwind: "$author" },
        ])
        .toArray();
    await warm(WARMUP_RUNS, (k) => run(k));
    const samples: number[] = [];
    let rows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value, ms } = await timed(() => run(i));
      samples.push(ms);
      rows += value.length;
    }
    check(rows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows, include: "aggregate_lookup" });
  });

  await sink.run("query_search", "query_complex_filters", async () => {
    const terms = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"];
    const samples: number[] = [];
    let hits = 0;
    const run = (i: number) => {
      const term = terms[i % terms.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      const filter = {
        category: { $in: cats },
        title: { $regex: escapeRegex(term), $options: "i" },
        $or: [{ score: { $gte: 500 } }, { views: { $lt: 25 } }],
        published: { $not: { $eq: false } },
      };
      return { term, cats, promise: articles.find(filter).sort({ score: -1 }).limit(w.queryLimit).toArray() };
    };
    await warm(WARMUP_RUNS, (k) => run(k).promise);
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const docs = await q.promise;
      samples.push(now() - t0);
      for (const d of docs) {
        const ok =
          q.cats.includes(String(d["category"])) &&
          String(d["title"]).toLowerCase().includes(q.term.toLowerCase()) &&
          (Number(d["score"]) >= 500 || Number(d["views"] ?? 0) < 25) &&
          d["published"] !== false;
        check(ok, `complex ${i} returned non-matching doc`);
      }
      hits += docs.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits });
  });

  await sink.run("query_search", "query_cursor_stream", async () => {
    const expected = w.bulkBatches * w.bulkBatchSize;
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    const started = now();
    let t0 = now();
    const cursor = articles.find({ category: "bulk" }, { batchSize: w.cursorPageSize });
    for await (const doc of cursor) {
      check(doc["category"] === "bulk", "cursor doc category");
      seen++;
      if (cursor.bufferedCount() === 0) {
        samples.push(now() - t0);
        pages++;
        t0 = now();
      }
    }
    const wallMs = now() - started;
    check(seen === expected, `cursor saw ${seen}, expected ${expected}`);
    return wallRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize, mode: "server_cursor_getMore" });
  });

  await sink.run("query_search", "search_bm25", async () => {
    const terms = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"];
    const run = (i: number) =>
      articles
        .find({ $text: { $search: terms[i % terms.length] ?? "sqlite" }, published: true }, { projection: { title: 1, score: { $meta: "textScore" } } })
        .sort({ score: { $meta: "textScore" } })
        .limit(15)
        .toArray();
    await warm(WARMUP_RUNS, (k) => run(k));
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.searchCount; i++) {
      const { value, ms } = await timed(() => run(i));
      samples.push(ms);
      check(value.length > 0, `search ${i} returned 0 hits`);
      hits += value.length;
    }
    return seqRow("query_search", "search_bm25", samples, w.searchCount, "searches", { hits, engine: "mongo_text_score", ranking: "tf_idf_text_index_not_bm25" });
  });

  await sink.run("query_search", "aggregate_groupby", async () => {
    const run = () =>
      articles
        .aggregate([
          { $match: { published: true } },
          { $group: { _id: "$category", docs: { $sum: 1 }, total_views: { $sum: "$views" }, avg_score: { $avg: "$score" }, max_score: { $max: "$score" } } },
        ])
        .toArray();
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let groups = 0;
    for (let i = 0; i < w.aggregateCount; i++) {
      const { value, ms } = await timed(run);
      samples.push(ms);
      groups = value.length;
      check(groups > 0, "aggregate returned 0 groups");
    }
    return seqRow("query_search", "aggregate_groupby", samples, w.aggregateCount, "aggs", { groups });
  });

  await sink.run("transactions", "tx_multi_collection", async () => {
    const total = w.txCount + WARMUP_RUNS;
    const seeded = await scratch.insertMany(Array.from({ length: total }, (_, i) => ({ step: i })));
    const scratchIds = Object.values(seeded.insertedIds) as ObjectId[];
    check(scratchIds.length === total, "tx scratch seed");
    const session: ClientSession = primary.startSession();
    try {
      const runTx = async (i: number): Promise<number> => {
        const authorId = `tx_author_${i}` as unknown as ObjectId;
        const t0 = now();
        await session.withTransaction(async () => {
          await authors.updateOne({ _id: authorId }, { $set: { name: `Tx Author ${i}`, email: `tx-${i}@example.com`, region: "gru" } }, { upsert: true, session });
          await articles.insertOne({ ...makeArticle(30_000 + i, `tx_author_${i}`, categories, "tx"), v: 1 }, { session });
          const upd = await articles.updateOne({ _id: idAt(i) }, { $set: { views: 9000 + i }, $inc: { v: 1 } }, { session });
          const del = await scratch.deleteOne({ _id: scratchIds[i] ?? new ObjectId() }, { session });
          check(upd.modifiedCount === 1 && del.deletedCount === 1, `tx ${i} affected docs`);
        });
        return now() - t0;
      };
      await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
      const samples: number[] = [];
      for (let i = 0; i < w.txCount; i++) {
        samples.push(await runTx(i));
      }
      return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, txMs: round(sum(samples), 2), mode: "session_withTransaction" });
    } finally {
      await session.endSession();
    }
  });

  await sink.run("realtime", "sse_change_stream", async () => {
    const rt = workload.realtime;
    const category = `sse_${Date.now()}`;
    const issued = new Map<string, number>();
    const received = new Map<string, number>();
    let probeSeen = false;
    const stream = articles.watch([{ $match: { operationType: "insert", "fullDocument.category": category } }]);
    stream.on("change", (change: Document) => {
      const id = String((change["documentKey"] as Document | undefined)?.["_id"] ?? "");
      if (id.startsWith("probe_")) {
        probeSeen = true;
        return;
      }
      if (issued.has(id) && !received.has(id)) {
        received.set(id, now());
      }
    });
    try {
      for (let p = 0; !probeSeen; p++) {
        check(p < 200, "change stream never delivered probe");
        await articles.insertOne({ _id: `probe_${category}_${p}` as unknown as ObjectId, ...article(p, category) });
        await waitUntil(() => probeSeen, 250, () => "").catch(() => undefined);
      }
      const started = now();
      for (let i = 0; i < rt.sseEvents; i++) {
        const id = `sse_${category}_${i}`;
        issued.set(id, now());
        await articles.insertOne({ _id: id as unknown as ObjectId, ...article(i, category) });
      }
      await waitUntil(() => received.size >= rt.sseEvents, rt.timeoutMs, () => `change stream stalled at ${received.size}/${rt.sseEvents}`);
      const samples = [...received].map(([id, t]) => t - (issued.get(id) ?? t));
      return wallRow("realtime", "sse_change_stream", samples, Math.max(...received.values()) - started, rt.sseEvents, "events", { transport: "change_stream" });
    } finally {
      await stream.close().catch(() => undefined);
    }
  });

  await sink.run("replication", "repl_causal_read", async () => {
    const count = workload.replication.causalReads;
    const secOrders = secondary.db("bench").collection("repl_orders");
    const ps = primary.startSession({ causalConsistency: true });
    const ss = secondary.startSession({ causalConsistency: true });
    try {
      const samples: number[] = [];
      const started = now();
      for (let i = 0; i < count; i++) {
        const t0 = now();
        const res = await orders.insertOne({ code: `p-${i}`, origin: "primary", amount: 100 + i }, { session: ps });
        if (ps.clusterTime !== undefined) {
          ss.advanceClusterTime(ps.clusterTime);
        }
        if (ps.operationTime !== undefined) {
          ss.advanceOperationTime(ps.operationTime);
        }
        const doc = await secOrders.findOne({ _id: res.insertedId }, { session: ss });
        samples.push(now() - t0);
        check(doc?.["code"] === `p-${i}`, `secondary causal read ${i} missed write`);
      }
      const hello2 = await secondary.db("admin").command({ hello: 1 });
      check(hello2["secondary"] === true, "repl reads did not target the secondary");
      return wallRow("replication", "repl_causal_read", samples, now() - started, count, "roundtrips", { mode: "causal_session_afterClusterTime", readTarget: "secondary" });
    } finally {
      await ss.endSession();
      await ps.endSession();
    }
  });

  sink.skip("backups", "backup_create", "no in-database backup API (mongodump is an external tool)");
  sink.skip("storage", "tiering_evict", "no native cold-tier eviction");
  sink.skip("files", "files_upload_small", "GridFS is a driver-side chunking convention, not benchmarked");
  sink.skip("platform", "auth_login", "no application auth API (database users only)");

  return { sdk: "mongo", runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: sink.rows };
}

if (import.meta.main) {
  runCli(["--competitors", "mongo", ...process.argv.slice(2)], { mongo: runMongo });
}
