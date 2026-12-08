import { field, type SdkResult } from "@terrascale/sdk";
import type { FeatureBenchRow } from "../lib/report.ts";
import {
  check,
  createRunner,
  ensureCollections,
  mean,
  must,
  now,
  percentile,
  round,
  seqRow,
  splitEvenly,
  sum,
  timed,
  wallRow,
  warm,
  WARMUP_RUNS,
  type BenchClients,
  type BenchEnv,
} from "./common.ts";
import { articlesDef, authorsDef, makeArticle, makeLargeDoc, scratchDef } from "./schema.ts";

export type DocSelection = { readonly docs: boolean; readonly query: boolean; readonly tx: boolean };

function expectError<T>(result: SdkResult<T>, code: string, label: string): void {
  check(!result.ok, `${label}: expected ${code} but the write succeeded`);
  if (!result.ok) {
    check(result.error.code === code, `${label}: expected ${code}, got ${result.error.code} (${result.error.status ?? "n/a"})`);
  }
}

export async function runDocBenchmarks(env: BenchEnv, clients: BenchClients, selection: DocSelection): Promise<FeatureBenchRow[]> {
  const db = clients.main.db(env.projectId, env.mainDb);
  await ensureCollections(db, [authorsDef, articlesDef, scratchDef]);
  const authors = db.collection(authorsDef);
  const articles = db.collection(articlesDef);
  const scratch = db.collection(scratchDef);
  const w = env.workload.docs;
  const categories = env.workload.categories;
  const tag = env.runTag;

  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 8; i++) {
    const email = `author-${env.sdk}-${tag}-${i}@example.com`;
    const a = must(await authors.insert({ name: `Author ${i}`, email, region: i % 2 === 0 ? "gru" : "fra" }), `seed author ${i}`);
    authorIds.push(a.id);
    authorEmails.push(email);
  }
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";

  for (let i = 0; i < 10; i++) {
    must(await articles.query().whereEq("category", "warmup").limit(1).run(), "connection warmup");
  }

  const ids: string[] = [];
  const rows: FeatureBenchRow[] = [];
  const runOne = createRunner(rows);

  await runOne("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, async (k) => must(await articles.insert(makeArticle(k, authorAt(k), categories, "warmup")), `warm insert ${k}`));
    const samples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const { value: doc, ms } = await timed(async () => must(await articles.insert(makeArticle(i, authorAt(i), categories)), `insert ${i}`));
      samples.push(ms);
      ids.push(doc.id);
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs");
  });
  check(ids.length > 0, "doc_insert produced no documents for dependent benchmarks");

  await runOne("doc_api", "doc_get_include", async () => {
    await warm(WARMUP_RUNS, async (k) => must(await articles.get(ids[k % ids.length] ?? "", { include: ["author"] }), `warm get ${k}`));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = ids[i % ids.length] ?? "";
      const { value: doc, ms } = await timed(async () => must(await articles.get(id, { include: ["author"] }), `get ${id}`));
      samples.push(ms);
      check(doc.id === id, `get returned ${doc.id} for ${id}`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads");
  });

  await runOne("doc_api", "doc_update_cas", async () => {
    const casUpdate = async (i: number): Promise<number> => {
      const id = ids[i % ids.length] ?? "";
      const current = must(await articles.get(id), `get before cas ${id}`);
      const { value: updated, ms } = await timed(async () =>
        must(await articles.update(id, { views: 1000 + i }, { expectedUpdatedAt: current.updatedAt, unset: ["rating"] }), `update cas ${id}`),
      );
      check(updated.data.views === 1000 + i && (updated.data.rating ?? null) === null, `cas update ${id}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => casUpdate(w.updateCas + k));
    const samples: number[] = [];
    for (let i = 0; i < w.updateCas; i++) {
      samples.push(await casUpdate(i));
    }
    return seqRow("doc_api", "doc_update_cas", samples, w.updateCas, "updates");
  });

  await runOne("doc_api", "doc_cas_contention", async () => {
    const counter = must(await scratch.insert({ kind: "counter", counter: 0, tag }), "seed counter");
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
            const current = must(await scratch.get(counter.id), `counter read ${worker}`);
            const value = Number(current.data["counter"] ?? 0);
            const res = await scratch.update(counter.id, { counter: value + 1 }, { expectedUpdatedAt: current.updatedAt });
            if (res.ok) {
              break;
            }
            if (res.error.code !== "precondition_failed") {
              throw new Error(`counter update ${worker}: ${res.error.code} (${res.error.status ?? "n/a"}): ${res.error.message}`);
            }
            retries++;
          }
          samples.push(now() - t0);
        }
      }),
    );
    const wallMs = now() - started;
    const final = Number(must(await scratch.get(counter.id), "counter final").data["counter"] ?? -1);
    check(final === w.casContentionOps, `counter final ${final}, expected ${w.casContentionOps} (lost updates)`);
    return wallRow("doc_api", "doc_cas_contention", samples, wallMs, w.casContentionOps, "increments", {
      workers: shares.length,
      retries,
      finalValue: final,
    });
  });

  await runOne("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const uniqueSamples: number[] = [];
    const fkSamples: number[] = [];
    for (let i = 0; i < runs; i++) {
      const email = authorEmails[i % authorEmails.length] ?? "";
      const dup = await timed(() => authors.insert({ name: `Dup ${i}`, email, region: "gru" }));
      expectError(dup.value, "unique_violation", `duplicate email ${i}`);
      uniqueSamples.push(dup.ms);
      const orphan = await timed(() => articles.insert(makeArticle(i, `missing_author_${tag}_${i}`, categories, "orphan")));
      expectError(orphan.value, "foreign_key_violation", `bogus author_id ${i}`);
      fkSamples.push(orphan.ms);
    }
    const sortedUnique = [...uniqueSamples].sort((a, b) => a - b);
    const sortedFk = [...fkSamples].sort((a, b) => a - b);
    return seqRow("doc_api", "doc_constraints", [...uniqueSamples, ...fkSamples], runs * 2, "rejects", {
      uniqueRejects: runs,
      fkRejects: runs,
      uniqueP50Ms: round(percentile(sortedUnique, 50), 3),
      fkP50Ms: round(percentile(sortedFk, 50), 3),
    });
  });

  await runOne("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const docBytes = Buffer.byteLength(JSON.stringify(doc), "utf8");
    check(docBytes >= w.largeDocBytes, `large doc is ${docBytes} bytes, expected >= ${w.largeDocBytes}`);
    const inserted = await timed(async () => must(await scratch.insert(doc), "insert large doc"));
    const id = inserted.value.id;
    await warm(WARMUP_RUNS, async (k) => must(await scratch.get(id), `warm large get ${k}`));
    const fullSamples: number[] = [];
    const selectSamples: number[] = [];
    let selectBytes = 0;
    for (let r = 0; r < w.largeDocRuns; r++) {
      const full = await timed(async () => must(await scratch.get(id), `large full get ${r}`));
      fullSamples.push(full.ms);
      const chunks = full.value.data["chunks"];
      check(Array.isArray(chunks) && chunks.length === (doc["chunks"] as unknown[]).length, `large full get ${r} chunk count`);
      const projected = await timed(async () => must(await scratch.get(id, { select: ["kind", "owner"] }), `large select get ${r}`));
      selectSamples.push(projected.ms);
      check(projected.value.data["owner"] === "owner-0" && !("chunks" in projected.value.data), `select projection ${r} returned chunks`);
      selectBytes = Buffer.byteLength(JSON.stringify(projected.value.data), "utf8");
    }
    const sortedSelect = [...selectSamples].sort((a, b) => a - b);
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", {
      docBytes,
      selectBytes,
      insertMs: round(inserted.ms, 3),
      selectP50Ms: round(percentile(sortedSelect, 50), 3),
      selectMeanMs: round(mean(selectSamples), 3),
      fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2),
    }, docBytes * w.largeDocRuns);
  });

  await runOne("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const docId = `upsert_${env.sdk}_${tag}_${i}`.replace(/[^a-zA-Z0-9_-]/g, "_");
      const t0 = now();
      const upserted = must(await articles.upsert(docId, makeArticle(i, authorAt(i), categories, "ephemeral")), `upsert ${i}`);
      must(await articles.delete(docId, { expectedUpdatedAt: upserted.updatedAt }), `delete ${i}`);
      return now() - t0;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles");
  });

  await runOne("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const docsPerWorker = 4;
    const seeded = must(
      await articles.bulkInsert(
        Array.from({ length: shares.length * docsPerWorker }, (_, k) => ({ ...makeArticle(40_000 + k, authorAt(k), categories, "concurrent"), views: 0 })),
      ),
      "seed concurrent docs",
    );
    check(seeded.items.length === shares.length * docsPerWorker, "concurrent seed count");
    const owned = (worker: number): string[] => seeded.items.slice(worker * docsPerWorker, (worker + 1) * docsPerWorker).map((d) => d.id);
    const samples: number[] = [];
    let reads = 0;
    let writes = 0;
    const started = now();
    await Promise.all(
      shares.map(async (share, worker) => {
        const mine = owned(worker);
        const lastWritten = new Map<string, number>(mine.map((id) => [id, 0]));
        for (let j = 0; j < share; j++) {
          const id = mine[Math.floor(j / 2) % mine.length] ?? "";
          const t0 = now();
          if (j % 2 === 0) {
            const doc = must(await articles.get(id), `concurrent get ${id}`);
            samples.push(now() - t0);
            check(doc.data.views === lastWritten.get(id), `worker ${worker} read ${doc.data.views ?? "null"} expected ${lastWritten.get(id) ?? "?"}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            must(await articles.update(id, { views: value }), `concurrent update ${id}`);
            samples.push(now() - t0);
            lastWritten.set(id, value);
            writes++;
          }
        }
      }),
    );
    const wallMs = now() - started;
    check(reads + writes === w.concurrentTotal, `concurrent ops ${reads + writes}, expected ${w.concurrentTotal}`);
    return wallRow("doc_api", "doc_concurrent_rw", samples, wallMs, w.concurrentTotal, "ops", { workers: shares.length, reads, writes });
  });

  await runOne("doc_api", "bulk_insert", async () => {
    const samples: number[] = [];
    for (let b = 0; b < w.bulkBatches; b++) {
      const docs = Array.from({ length: w.bulkBatchSize }, (_, k) => makeArticle(10_000 + b * w.bulkBatchSize + k, authorAt(k), categories, "bulk"));
      const { value: inserted, ms } = await timed(async () => must(await articles.bulkInsert(docs), `bulkInsert ${b}`));
      samples.push(ms);
      check(inserted.items.length === w.bulkBatchSize, `bulkInsert batch ${b} count`);
    }
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize });
  });

  const bulkRounds = 3;
  const seedBulk = async (category: string, offset: number): Promise<void> => {
    const docs = Array.from({ length: w.bulkUpdateDeleteCount }, (_, k) => makeArticle(offset + k, authorAt(k), categories, category));
    for (let start = 0; start < docs.length; start += 250) {
      must(await articles.bulkInsert(docs.slice(start, start + 250)), `seed ${category}`);
    }
  };

  await runOne("doc_api", "bulk_update", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_upd_${r}`;
      await seedBulk(category, 20_000 + r * 1000);
      const { value: updated, ms } = await timed(async () => must(await articles.bulkUpdate({ category }, { views: 777 + r }), `bulkUpdate ${r}`));
      samples.push(ms);
      check(updated.affected === w.bulkUpdateDeleteCount, `bulkUpdate ${r} affected ${updated.affected}`);
      must(await articles.bulkDelete({ category }), `cleanup ${category}`);
    }
    return seqRow("doc_api", "bulk_update", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });

  await runOne("doc_api", "bulk_delete", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_del_${r}`;
      await seedBulk(category, 25_000 + r * 1000);
      const { value: deleted, ms } = await timed(async () => must(await articles.bulkDelete({ category }), `bulkDelete ${r}`));
      samples.push(ms);
      check(deleted.affected === w.bulkUpdateDeleteCount, `bulkDelete ${r} affected ${deleted.affected}`);
    }
    return seqRow("doc_api", "bulk_delete", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });

  await runOne("doc_api", "collection_export", async () => {
    const runs = 3;
    const samples: number[] = [];
    const parseSamples: number[] = [];
    let totalBytes = 0;
    let totalLines = 0;
    for (let r = 0; r < runs; r++) {
      const { value: ndjson, ms } = await timed(async () => must(await articles.export({ format: "ndjson", where: { category: "bulk" }, limit: w.exportLimit }), `export ${r}`));
      samples.push(ms);
      const p0 = now();
      const lines = ndjson.split("\n").filter((l) => l.trim().length > 0).length;
      parseSamples.push(now() - p0);
      check(lines === Math.min(w.exportLimit, w.bulkBatches * w.bulkBatchSize), `export ${r} returned ${lines} lines`);
      totalLines += lines;
      totalBytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, totalLines, "docs", { runs, bytes: totalBytes, splitMeanMs: round(mean(parseSamples), 3) }, totalBytes);
  });

  await runOne("doc_api", "schema_evolve", async () => {
    const fieldName = `evo_${tag}`;
    const indexName = `idx_evo_${tag}`;
    const added = await timed(async () => must(await articles.addField(fieldName, field.whole({ min: 0 })), "addField"));
    check(added.value.fields.some((f) => f.name === fieldName), `addField did not register ${fieldName}`);
    const indexed = await timed(async () => must(await articles.createIndex(indexName, [fieldName, "score"]), "createIndex"));
    const indexes = must(await articles.listIndexes(), "listIndexes");
    check(indexes.some((i) => i.name === indexName), `index ${indexName} missing`);
    const populated = await timed(async () => must(await articles.bulkUpdate({ category: "bulk" }, { [fieldName]: 7 }), "populate new field"));
    const expected = w.bulkBatches * w.bulkBatchSize;
    check(populated.value.affected === expected, `populate affected ${populated.value.affected}, expected ${expected}`);
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value: page, ms } = await timed(async () =>
        must(await articles.query().whereEq(fieldName, 7).whereGte("score", 0).sort("score", "desc").limit(50).run(), `query new field ${q}`),
      );
      querySamples.push(ms);
      check(page.total === expected && page.items.every((d) => d.data[fieldName] === 7), `new field query ${q} matched ${page.total}`);
    }
    return seqRow("doc_api", "schema_evolve", [added.ms, indexed.ms], 2, "ddl", {
      addFieldMs: round(added.ms, 3),
      createIndexMs: round(indexed.ms, 3),
      populateMs: round(populated.ms, 3),
      queryMeanMs: round(mean(querySamples), 3),
      docs: expected,
    });
  });

  await runOne("query_search", "query_filtered_sort", async () => {
    const run = (i: number) =>
      articles
        .query()
        .whereEq("category", `cat-${i % categories}`)
        .whereGte("score", i % 50)
        .include("author")
        .sort("score", "desc")
        .limit(w.queryLimit)
        .run();
    await warm(WARMUP_RUNS, async (k) => must(await run(k), `warm query ${k}`));
    const samples: number[] = [];
    let totalRows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value: page, ms } = await timed(async () => must(await run(i), `query ${i}`));
      samples.push(ms);
      totalRows += page.items.length;
    }
    check(totalRows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows: totalRows });
  });

  await runOne("query_search", "query_complex_filters", async () => {
    const terms = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"];
    const run = (i: number) => {
      const term = terms[i % terms.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      return {
        term,
        cats,
        promise: articles.list({
          where: {
            category: { in: cats },
            title: { iContains: term },
            $or: [{ score: { gte: 500 } }, { views: { lt: 25 } }],
            $not: { published: false },
          },
          sort: ["-score"],
          limit: w.queryLimit,
          includeTotal: false,
        }),
      };
    };
    await warm(WARMUP_RUNS, async (k) => must(await run(k).promise, `warm complex ${k}`));
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const page = must(await q.promise, `complex query ${i}`);
      samples.push(now() - t0);
      for (const item of page.items) {
        const d = item.data;
        const ok =
          q.cats.includes(d.category) &&
          d.title.toLowerCase().includes(q.term.toLowerCase()) &&
          (d.score >= 500 || (d.views ?? 0) < 25) &&
          d.published !== false;
        check(ok, `complex filter ${i} returned non-matching doc ${item.id}`);
      }
      hits += page.items.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits });
  });

  await runOne("query_search", "query_cursor_stream", async () => {
    const expected = w.bulkBatches * w.bulkBatchSize;
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    const started = now();
    let t0 = now();
    for await (const page of articles.query().whereEq("category", "bulk").limit(w.cursorPageSize).includeTotal(false).streamPages()) {
      samples.push(now() - t0);
      seen += must(page, `cursor page ${pages}`).items.length;
      pages++;
      t0 = now();
    }
    const wallMs = now() - started;
    check(seen === expected, `cursor stream saw ${seen}, expected ${expected}`);
    return wallRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize });
  });

  await runOne("query_search", "search_bm25", async () => {
    const terms = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"];
    const run = (i: number) => articles.search(terms[i % terms.length] ?? "sqlite", { where: { published: true }, limit: 15 });
    await warm(WARMUP_RUNS, async (k) => must(await run(k), `warm search ${k}`));
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.searchCount; i++) {
      const { value: res, ms } = await timed(async () => must(await run(i), `search ${i}`));
      samples.push(ms);
      hits += res.items.length;
      check(res.items.length > 0, `search '${terms[i % terms.length] ?? ""}' returned 0 hits`);
    }
    return seqRow("query_search", "search_bm25", samples, w.searchCount, "searches", { hits });
  });

  await runOne("query_search", "aggregate_groupby", async () => {
    const run = () =>
      articles.aggregate({
        where: { published: true },
        groupBy: ["category"],
        metrics: [
          { as: "docs", function: "count" },
          { as: "total_views", function: "sum", field: "views" },
          { as: "avg_score", function: "avg", field: "score" },
          { as: "max_score", function: "max", field: "score" },
        ],
      });
    await warm(WARMUP_RUNS, async (k) => must(await run(), `warm aggregate ${k}`));
    const samples: number[] = [];
    let groups = 0;
    for (let i = 0; i < w.aggregateCount; i++) {
      const { value: agg, ms } = await timed(async () => must(await run(), `aggregate ${i}`));
      samples.push(ms);
      groups = agg.rows.length;
      check(groups > 0, "aggregate returned 0 groups");
    }
    return seqRow("query_search", "aggregate_groupby", samples, w.aggregateCount, "aggs", { groups });
  });

  await runOne("transactions", "tx_multi_collection", async () => {
    const totalTx = w.txCount + WARMUP_RUNS;
    const seeded = must(await scratch.bulkInsert(Array.from({ length: totalTx }, (_, i) => ({ step: i, tag }))), "seed tx scratch docs");
    check(seeded.items.length === totalTx, "tx scratch seed count");
    const runTx = async (i: number): Promise<number> => {
      const scratchId = seeded.items[i]?.id ?? "";
      const targetArticle = ids[i % ids.length] ?? "";
      const authorId = `tx_author_${tag}_${i}`;
      const { value: tx, ms } = await timed(async () =>
        must(
          await db.transaction((t) => {
            t.upsert(authorsDef, authorId, { name: `Tx Author ${i}`, email: `tx-${env.sdk}-${tag}-${i}@example.com`, region: "gru" })
              .create(articlesDef, makeArticle(30_000 + i, authorId, categories, "tx"))
              .update(articlesDef, targetArticle, { views: 9000 + i })
              .delete("scratch", scratchId);
          }),
          `tx ${i}`,
        ),
      );
      check(tx.results.length === 4, `tx ${i} expected 4 results, got ${tx.results.length}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
    const samples: number[] = [];
    for (let i = 0; i < w.txCount; i++) {
      samples.push(await runTx(i));
    }
    return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, txMs: round(sum(samples), 2) });
  });

  const wanted = (feature: string): boolean =>
    (feature === "doc_api" && selection.docs) || (feature === "query_search" && selection.query) || (feature === "transactions" && selection.tx);
  return rows.filter((row) => wanted(row.feature));
}
