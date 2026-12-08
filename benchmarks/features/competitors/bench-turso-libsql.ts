import { createClient, LibsqlError, type Client, type InStatement, type ResultSet, type Row } from "@libsql/client";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { check, latencyRow, makeArticle, now, percentile, round, type ArticleSeed, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { freePort, waitFor } from "./docker.ts";
import { makeLargeDoc, mean, RowSink, runCli, runtimeInfo, seqRow, splitEvenly, sum, timed, warm, WARMUP_RUNS, withStack } from "./run-competitors.ts";

const IMAGE = "ghcr.io/tursodatabase/libsql-server:d6c75af";
const SDK = "turso-libsql";
const TOPIC_TERMS = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"] as const;
const SEARCH_TERMS = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"] as const;


const SCHEMA: readonly string[] = [
  "CREATE TABLE authors (id TEXT PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, region TEXT)",
  "CREATE TABLE articles (id TEXT PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL, category TEXT NOT NULL, score INTEGER NOT NULL, views INTEGER, published INTEGER NOT NULL, rating REAL, author_id TEXT NOT NULL REFERENCES authors(id) ON DELETE CASCADE, version INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)",
  "CREATE INDEX articles_category_score ON articles(category, score)",
  "CREATE INDEX articles_author ON articles(author_id)",
  "CREATE VIRTUAL TABLE articles_fts USING fts5(title, body, content='articles', content_rowid='rowid')",
  "CREATE TRIGGER articles_fts_ai AFTER INSERT ON articles BEGIN INSERT INTO articles_fts(rowid, title, body) VALUES (new.rowid, new.title, new.body); END",
  "CREATE TRIGGER articles_fts_ad AFTER DELETE ON articles BEGIN INSERT INTO articles_fts(articles_fts, rowid, title, body) VALUES ('delete', old.rowid, old.title, old.body); END",
  "CREATE TRIGGER articles_fts_au AFTER UPDATE OF title, body ON articles BEGIN INSERT INTO articles_fts(articles_fts, rowid, title, body) VALUES ('delete', old.rowid, old.title, old.body); INSERT INTO articles_fts(rowid, title, body) VALUES (new.rowid, new.title, new.body); END",
  "CREATE TABLE scratch (id TEXT PRIMARY KEY, payload TEXT NOT NULL)",
  "CREATE TABLE repl_orders (id TEXT PRIMARY KEY, code TEXT NOT NULL, origin TEXT NOT NULL, amount INTEGER NOT NULL)",
];

const INSERT_ARTICLE =
  "INSERT INTO articles (id, title, body, category, score, views, published, rating, author_id, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?)";
const UPSERT_ARTICLE = `${INSERT_ARTICLE} ON CONFLICT(id) DO UPDATE SET title = excluded.title, body = excluded.body, category = excluded.category, score = excluded.score, views = excluded.views, published = excluded.published, rating = excluded.rating, author_id = excluded.author_id, version = articles.version + 1, updated_at = excluded.updated_at RETURNING version`;
const ARTICLE_WITH_AUTHOR =
  "SELECT a.id, a.title, a.body, a.category, a.score, a.views, a.published, a.rating, a.author_id, a.version, a.created_at, a.updated_at, au.name AS author_name, au.email AS author_email, au.region AS author_region FROM articles a LEFT JOIN authors au ON au.id = a.author_id";

const iso = (): string => new Date().toISOString();
const num = (row: Row | undefined, col: string): number => Number(row?.[col] ?? Number.NaN);
const str = (row: Row | undefined, col: string): string => String(row?.[col] ?? "");
const p50 = (xs: readonly number[]): number => round(percentile([...xs].sort((a, b) => a - b), 50), 3);

function articleArgs(id: string, a: ArticleSeed, views: number | null = a.views): InStatement {
  const ts = iso();
  return { sql: INSERT_ARTICLE, args: [id, a.title, a.body, a.category, a.score, views, a.published ? 1 : 0, a.rating, a.author_id, ts, ts] };
}

async function expectConstraint(fn: () => Promise<ResultSet>, pattern: RegExp, label: string): Promise<number> {
  const t0 = now();
  try {
    await fn();
  } catch (error) {
    const ms = now() - t0;
    const msg = error instanceof Error ? error.message : String(error);
    check(error instanceof LibsqlError && error.code.startsWith("SQLITE_CONSTRAINT") && pattern.test(msg), `${label}: unexpected error ${msg}`);
    return ms;
  }
  throw new Error(`assertion failed: ${label}: expected constraint violation but the write succeeded`);
}

async function waitVisible(client: Client, sql: string, args: (string | number)[], timeoutMs: number, label: string): Promise<{ row: Row; polls: number }> {
  const deadline = now() + timeoutMs;
  for (let polls = 1; ; polls++) {
    const rs = await client.execute({ sql, args });
    const row = rs.rows[0];
    if (row !== undefined) {
      return { row, polls };
    }
    check(now() < deadline, `${label}: not visible after ${timeoutMs}ms (${polls} polls)`);
  }
}

async function docBenchmarks(primary: Client, w: CompWorkload["docs"], categories: number, tag: string, sink: RowSink): Promise<string[]> {
  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 8; i++) {
    const id = `au_${tag}_${i}`;
    const email = `author-${SDK}-${tag}-${i}@example.com`;
    await primary.execute({ sql: "INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, ?)", args: [id, `Author ${i}`, email, i % 2 === 0 ? "gru" : "fra"] });
    authorIds.push(id);
    authorEmails.push(email);
  }
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";
  const ids: string[] = [];

  await sink.run("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, (k) => primary.execute(articleArgs(`warm_${tag}_${k}`, makeArticle(k, authorAt(k), categories, "warmup"))));
    const samples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const id = `art_${tag}_${i}`;
      const { value: rs, ms } = await timed(() => primary.execute(articleArgs(id, makeArticle(i, authorAt(i), categories))));
      check(rs.rowsAffected === 1, `insert ${id} affected ${rs.rowsAffected}`);
      samples.push(ms);
      ids.push(id);
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs", { mode: "primary-http" });
  });
  check(ids.length > 0, "doc_insert produced no documents for dependent benchmarks");

  await sink.run("doc_api", "doc_get_include", async () => {
    const get = (id: string) => primary.execute({ sql: `${ARTICLE_WITH_AUTHOR} WHERE a.id = ?`, args: [id] });
    await warm(WARMUP_RUNS, (k) => get(ids[k % ids.length] ?? ""));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = ids[i % ids.length] ?? "";
      const { value: rs, ms } = await timed(() => get(id));
      samples.push(ms);
      check(str(rs.rows[0], "id") === id && str(rs.rows[0], "author_name").startsWith("Author"), `get ${id} with author`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads", { mode: "sql-join" });
  });

  await sink.run("doc_api", "doc_update_cas", async () => {
    const casUpdate = async (i: number): Promise<number> => {
      const id = ids[i % ids.length] ?? "";
      const version = num((await primary.execute({ sql: "SELECT version FROM articles WHERE id = ?", args: [id] })).rows[0], "version");
      const { value: rs, ms } = await timed(() =>
        primary.execute({
          sql: "UPDATE articles SET views = ?, rating = NULL, version = version + 1, updated_at = ? WHERE id = ? AND version = ? RETURNING views, rating",
          args: [1000 + i, iso(), id, version],
        }),
      );
      check(rs.rowsAffected === 1 && num(rs.rows[0], "views") === 1000 + i && rs.rows[0]?.["rating"] === null, `cas update ${id}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => casUpdate(w.updateCas + k));
    const samples: number[] = [];
    for (let i = 0; i < w.updateCas; i++) {
      samples.push(await casUpdate(i));
    }
    return seqRow("doc_api", "doc_update_cas", samples, w.updateCas, "updates", { mode: "version-column" });
  });

  await sink.run("doc_api", "doc_cas_contention", async () => {
    const counterId = `counter_${tag}`;
    await primary.execute({ sql: "INSERT INTO scratch (id, payload) VALUES (?, '0')", args: [counterId] });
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
            const current = str((await primary.execute({ sql: "SELECT payload FROM scratch WHERE id = ?", args: [counterId] })).rows[0], "payload");
            const res = await primary.execute({ sql: "UPDATE scratch SET payload = ? WHERE id = ? AND payload = ?", args: [String(Number(current) + 1), counterId, current] });
            if (res.rowsAffected === 1) {
              break;
            }
            retries++;
          }
          samples.push(now() - t0);
        }
      }),
    );
    const wallMs = now() - started;
    const final = Number(str((await primary.execute({ sql: "SELECT payload FROM scratch WHERE id = ?", args: [counterId] })).rows[0], "payload"));
    check(final === w.casContentionOps, `counter final ${final}, expected ${w.casContentionOps} (lost updates)`);
    return latencyRow("doc_api", "doc_cas_contention", samples, wallMs, w.casContentionOps, "increments", { workers: shares.length, retries, finalValue: final });
  });

  await sink.run("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const uniqueSamples: number[] = [];
    const fkSamples: number[] = [];
    for (let i = 0; i < runs; i++) {
      const email = authorEmails[i % authorEmails.length] ?? "";
      uniqueSamples.push(
        await expectConstraint(
          () => primary.execute({ sql: "INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, 'gru')", args: [`dup_${tag}_${i}`, `Dup ${i}`, email] }),
          /UNIQUE/,
          `duplicate email ${i}`,
        ),
      );
      fkSamples.push(
        await expectConstraint(
          () => primary.execute(articleArgs(`orphan_${tag}_${i}`, makeArticle(i, `missing_author_${tag}_${i}`, categories, "orphan"))),
          /FOREIGN KEY/,
          `bogus author_id ${i}`,
        ),
      );
    }
    return seqRow("doc_api", "doc_constraints", [...uniqueSamples, ...fkSamples], runs * 2, "rejects", { uniqueRejects: runs, fkRejects: runs, uniqueP50Ms: p50(uniqueSamples), fkP50Ms: p50(fkSamples) });
  });

  await sink.run("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const json = JSON.stringify(doc);
    const docBytes = Buffer.byteLength(json, "utf8");
    check(docBytes >= w.largeDocBytes, `large doc is ${docBytes} bytes, expected >= ${w.largeDocBytes}`);
    const id = `large_${tag}`;
    const inserted = await timed(() => primary.execute({ sql: "INSERT INTO scratch (id, payload) VALUES (?, ?)", args: [id, json] }));
    const full = async (): Promise<Record<string, unknown>> =>
      JSON.parse(str((await primary.execute({ sql: "SELECT payload FROM scratch WHERE id = ?", args: [id] })).rows[0], "payload")) as Record<string, unknown>;
    await warm(WARMUP_RUNS, () => full());
    const fullSamples: number[] = [];
    const selectSamples: number[] = [];
    let selectBytes = 0;
    const expectedChunks = (doc["chunks"] as unknown[]).length;
    for (let r = 0; r < w.largeDocRuns; r++) {
      const f = await timed(full);
      fullSamples.push(f.ms);
      const chunks = f.value["chunks"];
      check(Array.isArray(chunks) && chunks.length === expectedChunks, `large full get ${r} chunk count`);
      const projected = await timed(() =>
        primary.execute({ sql: "SELECT json_extract(payload, '$.kind') AS kind, json_extract(payload, '$.owner') AS owner FROM scratch WHERE id = ?", args: [id] }),
      );
      selectSamples.push(projected.ms);
      const prow = projected.value.rows[0];
      check(str(prow, "owner") === "owner-0" && str(prow, "kind") === "large", `select projection ${r}`);
      selectBytes = Buffer.byteLength(JSON.stringify({ kind: str(prow, "kind"), owner: str(prow, "owner") }), "utf8");
    }
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", { docBytes, selectBytes, insertMs: round(inserted.ms, 3), selectP50Ms: p50(selectSamples), selectMeanMs: round(mean(selectSamples), 3), fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2), mode: "json-text-column + json_extract" }, docBytes * w.largeDocRuns);
  });

  await sink.run("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const id = `upsert_${tag}_${i}`;
      const a = makeArticle(i, authorAt(i), categories, "ephemeral");
      const ts = iso();
      const t0 = now();
      const up = await primary.execute({ sql: UPSERT_ARTICLE, args: [id, a.title, a.body, a.category, a.score, a.views, a.published ? 1 : 0, a.rating, a.author_id, ts, ts] });
      const del = await primary.execute({ sql: "DELETE FROM articles WHERE id = ? AND version = ?", args: [id, num(up.rows[0], "version")] });
      const ms = now() - t0;
      check(del.rowsAffected === 1, `delete ${id} affected ${del.rowsAffected}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles");
  });

  await sink.run("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const docsPerWorker = 4;
    const seedIds = Array.from({ length: shares.length * docsPerWorker }, (_, k) => `conc_${tag}_${k}`);
    await primary.batch(seedIds.map((id, k) => articleArgs(id, makeArticle(40_000 + k, authorAt(k), categories, "concurrent"), 0)), "write");
    const samples: number[] = [];
    let reads = 0;
    let writes = 0;
    const started = now();
    await Promise.all(
      shares.map(async (share, worker) => {
        const mine = seedIds.slice(worker * docsPerWorker, (worker + 1) * docsPerWorker);
        const lastWritten = new Map<string, number>(mine.map((id) => [id, 0]));
        for (let j = 0; j < share; j++) {
          const id = mine[Math.floor(j / 2) % mine.length] ?? "";
          const t0 = now();
          if (j % 2 === 0) {
            const rs = await primary.execute({ sql: "SELECT views FROM articles WHERE id = ?", args: [id] });
            samples.push(now() - t0);
            check(num(rs.rows[0], "views") === lastWritten.get(id), `worker ${worker} read stale views for ${id}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            const rs = await primary.execute({ sql: "UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE id = ?", args: [value, iso(), id] });
            samples.push(now() - t0);
            check(rs.rowsAffected === 1, `concurrent update ${id}`);
            lastWritten.set(id, value);
            writes++;
          }
        }
      }),
    );
    const wallMs = now() - started;
    check(reads + writes === w.concurrentTotal, `concurrent ops ${reads + writes}, expected ${w.concurrentTotal}`);
    return latencyRow("doc_api", "doc_concurrent_rw", samples, wallMs, w.concurrentTotal, "ops", { workers: shares.length, reads, writes, note: "single-writer sqld primary" });
  });

  const insertBatches = async (category: string, count: number, offset: number): Promise<void> => {
    for (let start = 0; start < count; start += 250) {
      const n = Math.min(250, count - start);
      await primary.batch(
        Array.from({ length: n }, (_, k) => articleArgs(`${category}_${tag}_${offset + start + k}`, makeArticle(offset + start + k, authorAt(k), categories, category))),
        "write",
      );
    }
  };

  await sink.run("doc_api", "bulk_insert", async () => {
    const samples: number[] = [];
    for (let b = 0; b < w.bulkBatches; b++) {
      const stmts = Array.from({ length: w.bulkBatchSize }, (_, k) => {
        const i = 10_000 + b * w.bulkBatchSize + k;
        return articleArgs(`bulk_${tag}_${i}`, makeArticle(i, authorAt(k), categories, "bulk"));
      });
      const { value: results, ms } = await timed(() => primary.batch(stmts, "write"));
      samples.push(ms);
      check(results.length === w.bulkBatchSize && results.every((r) => r.rowsAffected === 1), `bulk batch ${b} count`);
    }
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize, mode: "batch(write)" });
  });

  const bulkRounds = 3;
  await sink.run("doc_api", "bulk_update", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_upd_${r}`;
      await insertBatches(category, w.bulkUpdateDeleteCount, 20_000 + r * 1000);
      const { value: rs, ms } = await timed(() =>
        primary.execute({ sql: "UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE category = ?", args: [777 + r, iso(), category] }),
      );
      samples.push(ms);
      check(rs.rowsAffected === w.bulkUpdateDeleteCount, `bulk update ${r} affected ${rs.rowsAffected}`);
      await primary.execute({ sql: "DELETE FROM articles WHERE category = ?", args: [category] });
    }
    return seqRow("doc_api", "bulk_update", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });

  await sink.run("doc_api", "bulk_delete", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_del_${r}`;
      await insertBatches(category, w.bulkUpdateDeleteCount, 25_000 + r * 1000);
      const { value: rs, ms } = await timed(() => primary.execute({ sql: "DELETE FROM articles WHERE category = ?", args: [category] }));
      samples.push(ms);
      check(rs.rowsAffected === w.bulkUpdateDeleteCount, `bulk delete ${r} affected ${rs.rowsAffected}`);
    }
    return seqRow("doc_api", "bulk_delete", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });

  await sink.run("doc_api", "collection_export", async () => {
    const runs = 3;
    const samples: number[] = [];
    let totalBytes = 0;
    let totalLines = 0;
    const expected = Math.min(w.exportLimit, w.bulkBatches * w.bulkBatchSize);
    for (let r = 0; r < runs; r++) {
      const { value: ndjson, ms } = await timed(async () => {
        const rs = await primary.execute({ sql: "SELECT * FROM articles WHERE category = 'bulk' ORDER BY id LIMIT ?", args: [w.exportLimit] });
        return rs.rows.map((row) => JSON.stringify(Object.fromEntries(rs.columns.map((c) => [c, row[c] ?? null])))).join("\n");
      });
      samples.push(ms);
      const lines = ndjson.split("\n").filter((l) => l.trim().length > 0).length;
      check(lines === expected, `export ${r} returned ${lines} lines, expected ${expected}`);
      totalLines += lines;
      totalBytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, totalLines, "docs", { runs, bytes: totalBytes, mode: "select + client ndjson" }, totalBytes);
  });

  await sink.run("doc_api", "schema_evolve", async () => {
    const col = `evo_${tag}`;
    const indexName = `idx_evo_${tag}`;
    const added = await timed(() => primary.execute(`ALTER TABLE articles ADD COLUMN ${col} INTEGER CHECK (${col} >= 0)`));
    const info = await primary.execute("PRAGMA table_info(articles)");
    check(info.rows.some((r) => str(r, "name") === col), `ALTER TABLE did not add ${col}`);
    const indexed = await timed(() => primary.execute(`CREATE INDEX ${indexName} ON articles(${col}, score)`));
    const idx = await primary.execute("PRAGMA index_list(articles)");
    check(idx.rows.some((r) => str(r, "name") === indexName), `index ${indexName} missing`);
    const expected = w.bulkBatches * w.bulkBatchSize;
    const populated = await timed(() => primary.execute(`UPDATE articles SET ${col} = 7 WHERE category = 'bulk'`));
    check(populated.value.rowsAffected === expected, `populate affected ${populated.value.rowsAffected}, expected ${expected}`);
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value: rs, ms } = await timed(() => primary.execute(`SELECT id, ${col} AS evo, (SELECT COUNT(*) FROM articles WHERE ${col} = 7 AND score >= 0) AS total FROM articles WHERE ${col} = 7 AND score >= 0 ORDER BY score DESC LIMIT 50`));
      querySamples.push(ms);
      check(num(rs.rows[0], "total") === expected && rs.rows.every((r) => num(r, "evo") === 7), `new column query ${q}`);
    }
    return seqRow("doc_api", "schema_evolve", [added.ms, indexed.ms], 2, "ddl", { addFieldMs: round(added.ms, 3), createIndexMs: round(indexed.ms, 3), populateMs: round(populated.ms, 3), queryMeanMs: round(mean(querySamples), 3), docs: expected, mode: "ALTER TABLE ADD COLUMN + CREATE INDEX" });
  });

  return ids;
}

async function queryBenchmarks(primary: Client, w: CompWorkload["docs"], categories: number, sink: RowSink): Promise<void> {
  await sink.run("query_search", "query_filtered_sort", async () => {
    const run = (i: number) =>
      primary.execute({ sql: `${ARTICLE_WITH_AUTHOR} WHERE a.category = ? AND a.score >= ? ORDER BY a.score DESC LIMIT ?`, args: [`cat-${i % categories}`, i % 50, w.queryLimit] });
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let totalRows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value: rs, ms } = await timed(() => run(i));
      samples.push(ms);
      totalRows += rs.rows.length;
    }
    check(totalRows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows: totalRows });
  });

  await sink.run("query_search", "query_complex_filters", async () => {
    const run = (i: number) => {
      const term = TOPIC_TERMS[i % TOPIC_TERMS.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      const promise = primary.execute({
        sql: "SELECT id, title, category, score, views, published FROM articles WHERE category IN (?, ?, ?, ?) AND title LIKE ? AND (score >= 500 OR views < 25) AND NOT (published = 0) ORDER BY score DESC LIMIT ?",
        args: [...cats, `%${term}%`, w.queryLimit],
      });
      return { term, cats, promise };
    };
    await warm(WARMUP_RUNS, (k) => run(k).promise);
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const rs = await q.promise;
      samples.push(now() - t0);
      for (const r of rs.rows) {
        const ok =
          q.cats.includes(str(r, "category")) &&
          str(r, "title").toLowerCase().includes(q.term.toLowerCase()) &&
          (num(r, "score") >= 500 || num(r, "views") < 25) &&
          num(r, "published") !== 0;
        check(ok, `complex filter ${i} returned non-matching row ${str(r, "id")}`);
      }
      hits += rs.rows.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits });
  });

  await sink.run("query_search", "query_cursor_stream", async () => {
    const expected = w.bulkBatches * w.bulkBatchSize;
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    let cursor = "";
    const started = now();
    for (;;) {
      const { value: rs, ms } = await timed(() =>
        primary.execute({ sql: "SELECT * FROM articles WHERE category = 'bulk' AND id > ? ORDER BY id LIMIT ?", args: [cursor, w.cursorPageSize] }),
      );
      if (rs.rows.length === 0) {
        break;
      }
      samples.push(ms);
      seen += rs.rows.length;
      pages++;
      cursor = str(rs.rows[rs.rows.length - 1], "id");
      if (rs.rows.length < w.cursorPageSize) {
        break;
      }
    }
    const wallMs = now() - started;
    check(seen === expected, `cursor stream saw ${seen}, expected ${expected}`);
    return latencyRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize, mode: "keyset" });
  });

  await sink.run("query_search", "search_bm25", async () => {
    const run = (i: number) =>
      primary.execute({
        sql: "SELECT a.id, a.title, bm25(articles_fts) AS rank FROM articles_fts JOIN articles a ON a.rowid = articles_fts.rowid WHERE articles_fts MATCH ? AND a.published = 1 ORDER BY rank LIMIT 15",
        args: [SEARCH_TERMS[i % SEARCH_TERMS.length] ?? "sqlite"],
      });
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.searchCount; i++) {
      const { value: rs, ms } = await timed(() => run(i));
      samples.push(ms);
      hits += rs.rows.length;
      check(rs.rows.length > 0, `search '${SEARCH_TERMS[i % SEARCH_TERMS.length] ?? ""}' returned 0 hits`);
    }
    return seqRow("query_search", "search_bm25", samples, w.searchCount, "searches", { hits, mode: "fts5 external-content + bm25()" });
  });

  await sink.run("query_search", "aggregate_groupby", async () => {
    const run = () =>
      primary.execute(
        "SELECT category, COUNT(*) AS docs, SUM(views) AS total_views, AVG(score) AS avg_score, MAX(score) AS max_score FROM articles WHERE published = 1 GROUP BY category",
      );
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let groups = 0;
    for (let i = 0; i < w.aggregateCount; i++) {
      const { value: rs, ms } = await timed(run);
      samples.push(ms);
      groups = rs.rows.length;
      check(groups > 0, "aggregate returned 0 groups");
    }
    return seqRow("query_search", "aggregate_groupby", samples, w.aggregateCount, "aggs", { groups });
  });
}

async function txBenchmarks(primary: Client, w: CompWorkload["docs"], categories: number, tag: string, ids: readonly string[], sink: RowSink): Promise<void> {
  await sink.run("transactions", "tx_multi_collection", async () => {
    const totalTx = w.txCount + WARMUP_RUNS;
    const scratchIds = Array.from({ length: totalTx }, (_, i) => `txs_${tag}_${i}`);
    await primary.batch(scratchIds.map((id, i) => ({ sql: "INSERT INTO scratch (id, payload) VALUES (?, ?)", args: [id, JSON.stringify({ step: i, tag })] })), "write");
    const runTx = async (i: number): Promise<number> => {
      const authorId = `tx_author_${tag}_${i}`;
      const target = ids[i % ids.length] ?? "";
      const t0 = now();
      const tx = await primary.transaction("write");
      try {
        const upsert = await tx.execute({
          sql: "INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, 'gru') ON CONFLICT(id) DO UPDATE SET name = excluded.name, email = excluded.email, region = excluded.region",
          args: [authorId, `Tx Author ${i}`, `tx-${SDK}-${tag}-${i}@example.com`],
        });
        const created = await tx.execute(articleArgs(`tx_art_${tag}_${i}`, makeArticle(30_000 + i, authorId, categories, "tx")));
        const updated = await tx.execute({ sql: "UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE id = ?", args: [9000 + i, iso(), target] });
        const deleted = await tx.execute({ sql: "DELETE FROM scratch WHERE id = ?", args: [scratchIds[i] ?? ""] });
        check([upsert, created, updated, deleted].every((r) => r.rowsAffected === 1), `tx ${i} expected 4 affected rows`);
        await tx.commit();
      } finally {
        tx.close();
      }
      return now() - t0;
    };
    await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
    const samples: number[] = [];
    for (let i = 0; i < w.txCount; i++) {
      samples.push(await runTx(i));
    }
    return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, txMs: round(sum(samples), 2), mode: "interactive transaction(write)" });
  });
}

async function replicationBenchmarks(primary: Client, replica: Client, embedded: Client, wl: CompWorkload, tag: string, sink: RowSink): Promise<void> {
  const { causalReads, bidirectional, timeoutMs } = wl.replication;
  const insertOrder = (client: Client, id: string, origin: string, amount: number) =>
    client.execute({ sql: "INSERT INTO repl_orders (id, code, origin, amount) VALUES (?, ?, ?, ?)", args: [id, id, origin, amount] });
  const readOrder = "SELECT code, origin FROM repl_orders WHERE id = ?";

  await sink.run("replication", "repl_causal_read", async () => {
    const samples: number[] = [];
    const writeSamples: number[] = [];
    let polls = 0;
    const started = now();
    for (let i = 0; i < causalReads; i++) {
      const id = `causal_${tag}_${i}`;
      const t0 = now();
      await insertOrder(primary, id, "primary", 100 + i);
      writeSamples.push(now() - t0);
      const seen = await waitVisible(replica, readOrder, [id], timeoutMs, `replica causal read ${i}`);
      samples.push(now() - t0);
      polls += seen.polls;
      check(str(seen.row, "code") === id, `replica returned ${str(seen.row, "code")}`);
    }
    return latencyRow("replication", "repl_causal_read", samples, now() - started, causalReads, "roundtrips", { mode: "primary write -> poll sqld replica", polls, writeMeanMs: round(mean(writeSamples), 3), note: "async grpc frame replication; no causal bookmark, read polled until visible" });
  });

  await sink.run("replication", "repl_embedded_sync", async () => {
    const catchUp = await timed(() => embedded.sync());
    await warm(WARMUP_RUNS, async (k) => {
      await insertOrder(primary, `emb_warm_${tag}_${k}`, "primary", k);
      await embedded.sync();
    });
    const samples: number[] = [];
    const syncSamples: number[] = [];
    let frames = 0;
    const started = now();
    for (let i = 0; i < causalReads; i++) {
      const id = `emb_${tag}_${i}`;
      const t0 = now();
      await insertOrder(primary, id, "primary", 200 + i);
      const s0 = now();
      const rep = await embedded.sync();
      syncSamples.push(now() - s0);
      frames += rep?.frames_synced ?? 0;
      const rs = await embedded.execute({ sql: readOrder, args: [id] });
      samples.push(now() - t0);
      check(str(rs.rows[0], "code") === id, `embedded replica missing ${id} after sync`);
    }
    return latencyRow("replication", "repl_embedded_sync", samples, now() - started, causalReads, "roundtrips", { mode: "primary write -> embedded.sync() -> local read", syncMeanMs: round(mean(syncSamples), 3), syncP50Ms: p50(syncSamples), framesSynced: frames, catchUpMs: round(catchUp.ms, 3), catchUpFrames: catchUp.value?.frames_synced ?? 0 });
  });

  await sink.run("replication", "repl_bidirectional", async () => {
    const samples: number[] = [];
    const started = now();
    for (let i = 0; i < bidirectional; i++) {
      const id = `bi_${tag}_${i}`;
      const t0 = now();
      if (i % 2 === 0) {
        await insertOrder(primary, id, "primary", i);
        const seen = await waitVisible(replica, readOrder, [id], timeoutMs, `bi replica read ${i}`);
        check(str(seen.row, "origin") === "primary", "bi primary origin");
      } else {
        await insertOrder(replica, id, "replica", i);
        const rs = await primary.execute({ sql: readOrder, args: [id] });
        check(str(rs.rows[0], "origin") === "replica", "bi replica origin");
      }
      samples.push(now() - t0);
    }
    return latencyRow("replication", "repl_bidirectional", samples, now() - started, bidirectional, "roundtrips", { mode: "primary->replica read, replica-forwarded write->primary read", note: "single-writer replica write forwarding" });
  });
}


const SKIPPED: readonly (readonly [string, string, string])[] = [
  ["realtime", "live_query_e2e", "live queries"],
  ["realtime", "sse_change_stream", "change stream / SSE feed"],
  ["backups", "backup_create", "backup API (bottomless needs external S3)"],
  ["backups", "backup_restore", "restore API (bottomless needs external S3)"],
  ["tiering", "tiering_evict", "cold storage tiering"],
  ["tiering", "tiering_cold_hydrate", "cold storage tiering"],
  ["files", "files_upload_small", "file/object storage"],
  ["files", "files_upload_large", "file/object storage"],
  ["files", "files_download_stream", "file/object storage"],
  ["webhooks", "webhook_e2e_delivery", "webhooks"],
  ["replication", "repl_live_cross_node", "cross-node live subscriptions"],
  ["platform", "auth_login", "end-user auth"],
  ["atlas_edge", "edge_sdk_routed", "edge routing"],
];

export async function runTursoLibsql(workload: CompWorkload, cacheDir: string): Promise<CompRunnerReport> {
  const startedAt = new Date().toISOString();
  const sink = new RowSink({ engine: `libsql-server ${IMAGE.split(":")[1] ?? ""}`, client: "@libsql/client 0.18.0" });
  const tag = randomBytes(3).toString("hex");
  fs.mkdirSync(cacheDir, { recursive: true });
  const clients: Client[] = [];
  try {
    await withStack("libsql", async (stack, trackDir) => {
      const tmpDir = trackDir(fs.mkdtempSync(path.join(os.tmpdir(), "tsb-libsql-")));
      try {
        const pPort = await freePort();
        const rPort = await freePort();
        const primaryName = stack.runDetached("primary", ["-p", `127.0.0.1:${pPort}:8080`, "-e", "SQLD_NODE=primary", IMAGE]);
        stack.runDetached("replica", ["-p", `127.0.0.1:${rPort}:8080`, "-e", "SQLD_NODE=replica", "-e", `SQLD_PRIMARY_URL=http://${primaryName}:5001`, IMAGE]);
        for (const [label, port, suffix] of [["primary", pPort, "primary"], ["replica", rPort, "replica"]] as const) {
          await waitFor(`libsql ${label} /health`, 60_000, async () => (await fetch(`http://127.0.0.1:${port}/health`, { signal: AbortSignal.timeout(2000) })).status === 200).catch(
            (e: unknown) => {
              throw new Error(`${e instanceof Error ? e.message : String(e)}\n${stack.logs(suffix)}`);
            },
          );
        }
        const primary = createClient({ url: `http://127.0.0.1:${pPort}` });
        clients.push(primary);
        const replica = createClient({ url: `http://127.0.0.1:${rPort}` });
        clients.push(replica);
        await primary.execute("PRAGMA foreign_keys = ON");
        check(num((await primary.execute("PRAGMA foreign_keys")).rows[0], "foreign_keys") === 1, "foreign keys are not enforced on the primary");
        await primary.batch([...SCHEMA], "write");
        await waitFor("replica schema", workload.replication.timeoutMs, async () => {
          const rs = await replica.execute("SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'repl_orders'");
          return rs.rows.length === 1;
        });
        const embedded = createClient({ url: `file:${path.join(tmpDir, "emb.db")}`, syncUrl: `http://127.0.0.1:${pPort}`, syncInterval: 0 });
        clients.push(embedded);
        await embedded.sync();
        for (let k = 0; k < 10; k++) {
          await primary.execute("SELECT id FROM articles WHERE category = 'warmup' LIMIT 1");
          await replica.execute("SELECT id FROM repl_orders LIMIT 1");
          await embedded.execute("SELECT id FROM repl_orders LIMIT 1");
        }
        const ids = await docBenchmarks(primary, workload.docs, workload.categories, tag, sink);
        await queryBenchmarks(primary, workload.docs, workload.categories, sink);
        await txBenchmarks(primary, workload.docs, workload.categories, tag, ids, sink);
        await replicationBenchmarks(primary, replica, embedded, workload, tag, sink);
      } finally {
        for (const c of clients.splice(0)) {
          c.close();
        }
      }
    });
  } catch (error) {
    await sink.run("setup", "setup", () => Promise.reject(error));
  }
  for (const [feature, name, what] of SKIPPED) {
    sink.skip(feature, name, `libsql-server has no native ${what}`);
  }
  return { sdk: SDK, runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: sink.rows };
}

if (import.meta.main) {
  runCli(["--competitors", "turso-libsql", ...process.argv.slice(2)], { "turso-libsql": runTursoLibsql });
}
