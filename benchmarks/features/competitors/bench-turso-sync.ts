import { connect, type Database } from "@tursodatabase/sync";
import { spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { check, latencyRow, makeArticle, now, percentile, round, type ArticleSeed, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { ensureBinary, freePort, waitFor } from "./docker.ts";
import { makeLargeDoc, mean, RowSink, runCli, runtimeInfo, seqRow, splitEvenly, sum, timed, warm, WARMUP_RUNS, withStack } from "./run-competitors.ts";

const TURSO_VERSION = "0.8.4";
const TURSO_URL = `https://github.com/tursodatabase/turso/releases/download/v${TURSO_VERSION}/turso_cli-x86_64-unknown-linux-gnu.tar.xz`;
const TURSO_SHA256 = "8d30a4eb1b9f1d674067cbc13c9f30c33b5448488f1a90e55deafb1c5525793b";
const SERVER_IMAGE = "debian:bookworm-slim";
const SDK = "turso-sync";
const BULK_SYNC_ROWS = 500;
const BULK_SYNC_RUNS = 3;
const TOPIC_TERMS = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"] as const;
const SEARCH_TERMS = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"] as const;

type SqlRow = Record<string, unknown> | undefined;

const SCHEMA = `
CREATE TABLE authors (id TEXT PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, region TEXT);
CREATE TABLE articles (id TEXT PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL, category TEXT NOT NULL, score INTEGER NOT NULL, views INTEGER, published INTEGER NOT NULL, rating REAL, author_id TEXT NOT NULL REFERENCES authors(id) ON DELETE CASCADE, version INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
CREATE INDEX articles_category_score ON articles(category, score);
CREATE INDEX articles_author ON articles(author_id);
CREATE INDEX articles_fts ON articles USING fts(title, body);
CREATE TABLE scratch (id TEXT PRIMARY KEY, payload TEXT NOT NULL);
CREATE TABLE repl_orders (id TEXT PRIMARY KEY, code TEXT NOT NULL, origin TEXT NOT NULL, amount INTEGER NOT NULL);
`;

const INSERT_ARTICLE =
  "INSERT INTO articles (id, title, body, category, score, views, published, rating, author_id, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?)";
const UPSERT_ARTICLE = `${INSERT_ARTICLE} ON CONFLICT(id) DO UPDATE SET title = excluded.title, body = excluded.body, category = excluded.category, score = excluded.score, views = excluded.views, published = excluded.published, rating = excluded.rating, author_id = excluded.author_id, version = articles.version + 1, updated_at = excluded.updated_at`;
const ARTICLE_WITH_AUTHOR =
  "SELECT a.id, a.title, a.body, a.category, a.score, a.views, a.published, a.rating, a.author_id, a.version, a.created_at, a.updated_at, au.name AS author_name, au.email AS author_email, au.region AS author_region FROM articles a LEFT JOIN authors au ON au.id = a.author_id";
const LOCAL_READ = "local embedded read (no network)";
const LOCAL_PUSH = "local write + push() to sync server";

const iso = (): string => new Date().toISOString();
const num = (row: SqlRow, col: string): number => Number(row?.[col] ?? Number.NaN);
const str = (row: SqlRow, col: string): string => String(row?.[col] ?? "");
const p50 = (xs: readonly number[]): number => round(percentile([...xs].sort((a, b) => a - b), 50), 3);

function articleParams(id: string, a: ArticleSeed, views: number | null = a.views): unknown[] {
  const ts = iso();
  return [id, a.title, a.body, a.category, a.score, views, a.published ? 1 : 0, a.rating, a.author_id, ts, ts];
}

async function expectConstraint(fn: () => Promise<unknown>, pattern: RegExp, label: string): Promise<number> {
  const t0 = now();
  try {
    await fn();
  } catch (error) {
    const ms = now() - t0;
    const msg = error instanceof Error ? error.message : String(error);
    check(pattern.test(msg), `${label}: unexpected error ${msg}`);
    return ms;
  }
  throw new Error(`assertion failed: ${label}: expected constraint violation but the write succeeded`);
}

function findFile(dir: string, name: string): string | null {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isFile() && entry.name === name) {
      return full;
    }
    if (entry.isDirectory()) {
      const nested = findFile(full, name);
      if (nested !== null) {
        return nested;
      }
    }
  }
  return null;
}

function extractTursodb(archivePath: string, destDir: string): void {
  const work = fs.mkdtempSync(path.join(destDir, "tursodb-extract-"));
  try {
    const res = spawnSync("tar", ["-xJf", archivePath, "-C", work], { encoding: "utf8" });
    if (res.status !== 0) {
      throw new Error(`tar -xJf ${archivePath} failed: ${res.stderr}`);
    }
    const found = findFile(work, "tursodb");
    if (found === null) {
      throw new Error(`archive ${archivePath} contains no tursodb binary`);
    }
    fs.renameSync(found, path.join(destDir, "tursodb"));
  } finally {
    fs.rmSync(work, { recursive: true, force: true });
  }
}

async function pushTimed(db: Database): Promise<number> {
  const t0 = now();
  await db.push();
  return now() - t0;
}

async function docBenchmarks(a: Database, w: CompWorkload["docs"], categories: number, tag: string, sink: RowSink): Promise<string[]> {
  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 8; i++) {
    const id = `au_${tag}_${i}`;
    const email = `author-${SDK}-${tag}-${i}@example.com`;
    await a.run("INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, ?)", id, `Author ${i}`, email, i % 2 === 0 ? "gru" : "fra");
    authorIds.push(id);
    authorEmails.push(email);
  }
  await a.push();
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";
  const ids: string[] = [];

  await sink.run("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, async (k) => {
      await a.run(INSERT_ARTICLE, ...articleParams(`warm_${tag}_${k}`, makeArticle(k, authorAt(k), categories, "warmup")));
      await a.push();
    });
    const samples: number[] = [];
    const localSamples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const id = `art_${tag}_${i}`;
      const t0 = now();
      const res = await a.run(INSERT_ARTICLE, ...articleParams(id, makeArticle(i, authorAt(i), categories)));
      localSamples.push(now() - t0);
      await a.push();
      samples.push(now() - t0);
      check(res.changes === 1, `insert ${id} changed ${res.changes}`);
      ids.push(id);
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs", { mode: LOCAL_PUSH, localMeanMs: round(mean(localSamples), 3), localP50Ms: p50(localSamples), note: "durable comparison: each insert is pushed before the next" });
  });
  check(ids.length > 0, "doc_insert produced no documents for dependent benchmarks");

  await sink.run("doc_api", "doc_get_include", async () => {
    const get = (id: string): Promise<SqlRow> => a.get(`${ARTICLE_WITH_AUTHOR} WHERE a.id = ?`, id);
    await warm(WARMUP_RUNS, (k) => get(ids[k % ids.length] ?? ""));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = ids[i % ids.length] ?? "";
      const { value: row, ms } = await timed(() => get(id));
      samples.push(ms);
      check(str(row, "id") === id && str(row, "author_name").startsWith("Author"), `get ${id} with author`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads", { mode: LOCAL_READ });
  });

  await sink.run("doc_api", "doc_update_cas", async () => {
    const localSamples: number[] = [];
    const casUpdate = async (i: number): Promise<number> => {
      const id = ids[i % ids.length] ?? "";
      const version = num(await a.get("SELECT version FROM articles WHERE id = ?", id), "version");
      const t0 = now();
      const res = await a.run("UPDATE articles SET views = ?, rating = NULL, version = version + 1, updated_at = ? WHERE id = ? AND version = ?", 1000 + i, iso(), id, version);
      localSamples.push(now() - t0);
      await a.push();
      const ms = now() - t0;
      const after = await a.get("SELECT views, rating FROM articles WHERE id = ?", id);
      check(res.changes === 1 && num(after, "views") === 1000 + i && after?.["rating"] === null, `cas update ${id}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => casUpdate(w.updateCas + k));
    localSamples.length = 0;
    const samples: number[] = [];
    for (let i = 0; i < w.updateCas; i++) {
      samples.push(await casUpdate(i));
    }
    return seqRow("doc_api", "doc_update_cas", samples, w.updateCas, "updates", { mode: LOCAL_PUSH, localMeanMs: round(mean(localSamples), 3) });
  });

  await sink.run("doc_api", "doc_cas_contention", async () => {
    const counterId = `counter_${tag}`;
    await a.run("INSERT INTO scratch (id, payload) VALUES (?, '0')", counterId);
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
            const current = str(await a.get("SELECT payload FROM scratch WHERE id = ?", counterId), "payload");
            const res = await a.run("UPDATE scratch SET payload = ? WHERE id = ? AND payload = ?", String(Number(current) + 1), counterId, current);
            if (res.changes === 1) {
              break;
            }
            retries++;
          }
          samples.push(now() - t0);
        }
      }),
    );
    const wallMs = now() - started;
    const final = Number(str(await a.get("SELECT payload FROM scratch WHERE id = ?", counterId), "payload"));
    check(final === w.casContentionOps, `counter final ${final}, expected ${w.casContentionOps} (lost updates)`);
    const pushMs = await pushTimed(a);
    return latencyRow("doc_api", "doc_cas_contention", samples, wallMs, w.casContentionOps, "increments", { workers: shares.length, retries, finalValue: final, pushMs: round(pushMs, 3), mode: "local embedded file", note: "workers share one local connection; contention is local only, single push after" });
  });

  await sink.run("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const uniqueSamples: number[] = [];
    const fkSamples: number[] = [];
    for (let i = 0; i < runs; i++) {
      const email = authorEmails[i % authorEmails.length] ?? "";
      uniqueSamples.push(
        await expectConstraint(
          () => a.run("INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, 'gru')", `dup_${tag}_${i}`, `Dup ${i}`, email),
          /UNIQUE/,
          `duplicate email ${i}`,
        ),
      );
      fkSamples.push(
        await expectConstraint(
          () => a.run(INSERT_ARTICLE, ...articleParams(`orphan_${tag}_${i}`, makeArticle(i, `missing_author_${tag}_${i}`, categories, "orphan"))),
          /FOREIGN KEY/,
          `bogus author_id ${i}`,
        ),
      );
    }
    return seqRow("doc_api", "doc_constraints", [...uniqueSamples, ...fkSamples], runs * 2, "rejects", { uniqueRejects: runs, fkRejects: runs, uniqueP50Ms: p50(uniqueSamples), fkP50Ms: p50(fkSamples), mode: "local embedded constraint check" });
  });

  await sink.run("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const json = JSON.stringify(doc);
    const docBytes = Buffer.byteLength(json, "utf8");
    check(docBytes >= w.largeDocBytes, `large doc is ${docBytes} bytes, expected >= ${w.largeDocBytes}`);
    const id = `large_${tag}`;
    const inserted = await timed(async () => {
      await a.run("INSERT INTO scratch (id, payload) VALUES (?, ?)", id, json);
      await a.push();
    });
    const full = async (): Promise<Record<string, unknown>> =>
      JSON.parse(str(await a.get("SELECT payload FROM scratch WHERE id = ?", id), "payload")) as Record<string, unknown>;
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
      const projected = await timed((): Promise<SqlRow> => a.get("SELECT json_extract(payload, '$.kind') AS kind, json_extract(payload, '$.owner') AS owner FROM scratch WHERE id = ?", id));
      selectSamples.push(projected.ms);
      check(str(projected.value, "owner") === "owner-0" && str(projected.value, "kind") === "large", `select projection ${r}`);
      selectBytes = Buffer.byteLength(JSON.stringify({ kind: str(projected.value, "kind"), owner: str(projected.value, "owner") }), "utf8");
    }
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", { docBytes, selectBytes, insertMs: round(inserted.ms, 3), selectP50Ms: p50(selectSamples), selectMeanMs: round(mean(selectSamples), 3), fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2), mode: LOCAL_READ }, docBytes * w.largeDocRuns);
  });

  await sink.run("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const id = `upsert_${tag}_${i}`;
      const t0 = now();
      await a.run(UPSERT_ARTICLE, ...articleParams(id, makeArticle(i, authorAt(i), categories, "ephemeral")));
      const version = num(await a.get("SELECT version FROM articles WHERE id = ?", id), "version");
      const del = await a.run("DELETE FROM articles WHERE id = ? AND version = ?", id, version);
      await a.push();
      const ms = now() - t0;
      check(del.changes === 1, `delete ${id} changed ${del.changes}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles", { mode: LOCAL_PUSH, note: "one push per upsert+delete cycle" });
  });

  await sink.run("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const docsPerWorker = 4;
    const seedIds = Array.from({ length: shares.length * docsPerWorker }, (_, k) => `conc_${tag}_${k}`);
    await a.transactionAsync(async (t) => {
      for (const [k, id] of seedIds.entries()) {
        await t.run(INSERT_ARTICLE, ...articleParams(id, makeArticle(40_000 + k, authorAt(k), categories, "concurrent"), 0));
      }
    })();
    await a.push();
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
            const row = await a.get("SELECT views FROM articles WHERE id = ?", id);
            samples.push(now() - t0);
            check(num(row, "views") === lastWritten.get(id), `worker ${worker} read stale views for ${id}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            const res = await a.run("UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE id = ?", value, iso(), id);
            samples.push(now() - t0);
            check(res.changes === 1, `concurrent update ${id}`);
            lastWritten.set(id, value);
            writes++;
          }
        }
      }),
    );
    const wallMs = now() - started;
    check(reads + writes === w.concurrentTotal, `concurrent ops ${reads + writes}, expected ${w.concurrentTotal}`);
    const pushMs = await pushTimed(a);
    return latencyRow("doc_api", "doc_concurrent_rw", samples, wallMs, w.concurrentTotal, "ops", { workers: shares.length, reads, writes, pushMs: round(pushMs, 3), mode: "local embedded file", note: "workers share one local connection; single push after the run (not timed)" });
  });

  const insertTx = (category: string, count: number, offset: number) =>
    a.transactionAsync(async (t) => {
      for (let k = 0; k < count; k++) {
        await t.run(INSERT_ARTICLE, ...articleParams(`${category}_${tag}_${offset + k}`, makeArticle(offset + k, authorAt(k), categories, category)));
      }
    })();

  await sink.run("doc_api", "bulk_insert", async () => {
    const samples: number[] = [];
    const pushSamples: number[] = [];
    const localSamples: number[] = [];
    for (let b = 0; b < w.bulkBatches; b++) {
      const t0 = now();
      await insertTx("bulk", w.bulkBatchSize, 10_000 + b * w.bulkBatchSize);
      localSamples.push(now() - t0);
      pushSamples.push(await pushTimed(a));
      samples.push(now() - t0);
    }
    const total = num(await a.get("SELECT COUNT(*) AS n FROM articles WHERE category = 'bulk'"), "n");
    check(total === w.bulkBatches * w.bulkBatchSize, `bulk insert count ${total}`);
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize, pushMeanMs: round(mean(pushSamples), 3), localTxMeanMs: round(mean(localSamples), 3), mode: "local transaction + push()", note: "local tx cost includes per-row USING fts index maintenance" });
  });

  const bulkRounds = 3;
  await sink.run("doc_api", "bulk_update", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_upd_${r}`;
      await insertTx(category, w.bulkUpdateDeleteCount, 20_000 + r * 1000);
      await a.push();
      const t0 = now();
      const res = await a.run("UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE category = ?", 777 + r, iso(), category);
      await a.push();
      samples.push(now() - t0);
      check(res.changes === w.bulkUpdateDeleteCount, `bulk update ${r} changed ${res.changes}`);
      await a.run("DELETE FROM articles WHERE category = ?", category);
      await a.push();
    }
    return seqRow("doc_api", "bulk_update", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds, mode: LOCAL_PUSH });
  });

  await sink.run("doc_api", "bulk_delete", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_del_${r}`;
      await insertTx(category, w.bulkUpdateDeleteCount, 25_000 + r * 1000);
      await a.push();
      const t0 = now();
      const res = await a.run("DELETE FROM articles WHERE category = ?", category);
      await a.push();
      samples.push(now() - t0);
      check(res.changes === w.bulkUpdateDeleteCount, `bulk delete ${r} changed ${res.changes}`);
    }
    return seqRow("doc_api", "bulk_delete", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds, mode: LOCAL_PUSH });
  });

  await sink.run("doc_api", "collection_export", async () => {
    const runs = 3;
    const samples: number[] = [];
    let totalBytes = 0;
    let totalLines = 0;
    const expected = Math.min(w.exportLimit, w.bulkBatches * w.bulkBatchSize);
    for (let r = 0; r < runs; r++) {
      const { value: ndjson, ms } = await timed(async () => {
        const all: Record<string, unknown>[] = await a.all("SELECT * FROM articles WHERE category = 'bulk' ORDER BY id LIMIT ?", w.exportLimit);
        return all.map((row) => JSON.stringify(row)).join("\n");
      });
      samples.push(ms);
      const lines = ndjson.split("\n").filter((l) => l.trim().length > 0).length;
      check(lines === expected, `export ${r} returned ${lines} lines, expected ${expected}`);
      totalLines += lines;
      totalBytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, totalLines, "docs", { runs, bytes: totalBytes, mode: "local select + client ndjson" }, totalBytes);
  });

  await sink.run("doc_api", "schema_evolve", async () => {
    const col = `evo_${tag}`;
    const indexName = `idx_evo_${tag}`;
    const added = await timed(async () => {
      await a.exec(`ALTER TABLE articles ADD COLUMN ${col} INTEGER`);
      await a.push();
    });
    const info: Record<string, unknown>[] = await a.all("PRAGMA table_info(articles)");
    check(info.some((r) => str(r, "name") === col), `ALTER TABLE did not add ${col}`);
    const indexed = await timed(async () => {
      await a.exec(`CREATE INDEX ${indexName} ON articles(${col}, score)`);
      await a.push();
    });
    check(str(await a.get("SELECT name FROM sqlite_master WHERE type = 'index' AND name = ?", indexName), "name") === indexName, `index ${indexName} missing`);
    const expected = w.bulkBatches * w.bulkBatchSize;
    const populated = await timed(async () => {
      const res = await a.run(`UPDATE articles SET ${col} = 7 WHERE category = 'bulk'`);
      await a.push();
      return res;
    });
    check(populated.value.changes === expected, `populate changed ${populated.value.changes}, expected ${expected}`);
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value: page, ms } = await timed(async () => ({
        rows: (await a.all(`SELECT id, ${col} AS evo FROM articles WHERE ${col} = 7 AND score >= 0 ORDER BY score DESC LIMIT 50`)) as Record<string, unknown>[],
        total: num(await a.get(`SELECT COUNT(*) AS n FROM articles WHERE ${col} = 7 AND score >= 0`), "n"),
      }));
      querySamples.push(ms);
      check(page.total === expected && page.rows.every((r) => num(r, "evo") === 7), `new column query ${q}`);
    }
    return seqRow("doc_api", "schema_evolve", [added.ms, indexed.ms], 2, "ddl", { addFieldMs: round(added.ms, 3), createIndexMs: round(indexed.ms, 3), populateMs: round(populated.ms, 3), queryMeanMs: round(mean(querySamples), 3), docs: expected, mode: "local DDL + push()" });
  });

  return ids;
}

async function queryBenchmarks(a: Database, w: CompWorkload["docs"], categories: number, sink: RowSink): Promise<void> {
  await sink.run("query_search", "query_filtered_sort", async () => {
    const run = (i: number): Promise<Record<string, unknown>[]> =>
      a.all(`${ARTICLE_WITH_AUTHOR} WHERE a.category = ? AND a.score >= ? ORDER BY a.score DESC LIMIT ?`, `cat-${i % categories}`, i % 50, w.queryLimit);
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let totalRows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value: rows, ms } = await timed(() => run(i));
      samples.push(ms);
      totalRows += rows.length;
    }
    check(totalRows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows: totalRows, mode: LOCAL_READ });
  });

  await sink.run("query_search", "query_complex_filters", async () => {
    const run = (i: number) => {
      const term = TOPIC_TERMS[i % TOPIC_TERMS.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      const promise: Promise<Record<string, unknown>[]> = a.all(
        "SELECT id, title, category, score, views, published FROM articles WHERE category IN (?, ?, ?, ?) AND title LIKE ? AND (score >= 500 OR views < 25) AND NOT (published = 0) ORDER BY score DESC LIMIT ?",
        ...cats,
        `%${term}%`,
        w.queryLimit,
      );
      return { term, cats, promise };
    };
    await warm(WARMUP_RUNS, (k) => run(k).promise);
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const rows = await q.promise;
      samples.push(now() - t0);
      for (const r of rows) {
        const ok =
          q.cats.includes(str(r, "category")) &&
          str(r, "title").toLowerCase().includes(q.term.toLowerCase()) &&
          (num(r, "score") >= 500 || num(r, "views") < 25) &&
          num(r, "published") !== 0;
        check(ok, `complex filter ${i} returned non-matching row ${str(r, "id")}`);
      }
      hits += rows.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits, mode: LOCAL_READ });
  });

  await sink.run("query_search", "query_cursor_stream", async () => {
    const expected = w.bulkBatches * w.bulkBatchSize;
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    let cursor = "";
    const started = now();
    for (;;) {
      const { value: rows, ms } = await timed(
        (): Promise<Record<string, unknown>[]> => a.all("SELECT * FROM articles WHERE category = 'bulk' AND id > ? ORDER BY id LIMIT ?", cursor, w.cursorPageSize),
      );
      if (rows.length === 0) {
        break;
      }
      samples.push(ms);
      seen += rows.length;
      pages++;
      cursor = str(rows[rows.length - 1], "id");
      if (rows.length < w.cursorPageSize) {
        break;
      }
    }
    const wallMs = now() - started;
    check(seen === expected, `cursor stream saw ${seen}, expected ${expected}`);
    return latencyRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize, mode: `keyset, ${LOCAL_READ}` });
  });

  await sink.run("query_search", "search_bm25", async () => {
    const run = (i: number): Promise<Record<string, unknown>[]> => {
      const term = SEARCH_TERMS[i % SEARCH_TERMS.length] ?? "sqlite";
      return a.all(
        "SELECT id, title, fts_score(title, body, ?) AS rank FROM articles WHERE fts_match(title, body, ?) AND published = 1 ORDER BY rank DESC LIMIT 15",
        term,
        term,
      );
    };
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.searchCount; i++) {
      const { value: rows, ms } = await timed(() => run(i));
      samples.push(ms);
      hits += rows.length;
      check(rows.length > 0, `search '${SEARCH_TERMS[i % SEARCH_TERMS.length] ?? ""}' returned 0 hits`);
    }
    return seqRow("query_search", "search_bm25", samples, w.searchCount, "searches", { hits, mode: `USING fts index + fts_score(), ${LOCAL_READ}` });
  });

  await sink.run("query_search", "aggregate_groupby", async () => {
    const run = (): Promise<Record<string, unknown>[]> =>
      a.all("SELECT category, COUNT(*) AS docs, SUM(views) AS total_views, AVG(score) AS avg_score, MAX(score) AS max_score FROM articles WHERE published = 1 GROUP BY category");
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let groups = 0;
    for (let i = 0; i < w.aggregateCount; i++) {
      const { value: rows, ms } = await timed(run);
      samples.push(ms);
      groups = rows.length;
      check(groups > 0, "aggregate returned 0 groups");
    }
    return seqRow("query_search", "aggregate_groupby", samples, w.aggregateCount, "aggs", { groups, mode: LOCAL_READ });
  });
}

async function txBenchmarks(a: Database, w: CompWorkload["docs"], categories: number, tag: string, ids: readonly string[], sink: RowSink): Promise<void> {
  await sink.run("transactions", "tx_multi_collection", async () => {
    const totalTx = w.txCount + WARMUP_RUNS;
    const scratchIds = Array.from({ length: totalTx }, (_, i) => `txs_${tag}_${i}`);
    await a.transactionAsync(async (t) => {
      for (const [i, id] of scratchIds.entries()) {
        await t.run("INSERT INTO scratch (id, payload) VALUES (?, ?)", id, JSON.stringify({ step: i, tag }));
      }
    })();
    await a.push();
    const localSamples: number[] = [];
    const runTx = async (i: number): Promise<number> => {
      const authorId = `tx_author_${tag}_${i}`;
      const target = ids[i % ids.length] ?? "";
      const t0 = now();
      const changes = await a.transactionAsync(async (t) => [
        (
          await t.run(
            "INSERT INTO authors (id, name, email, region) VALUES (?, ?, ?, 'gru') ON CONFLICT(id) DO UPDATE SET name = excluded.name, email = excluded.email, region = excluded.region",
            authorId,
            `Tx Author ${i}`,
            `tx-${SDK}-${tag}-${i}@example.com`,
          )
        ).changes,
        (await t.run(INSERT_ARTICLE, ...articleParams(`tx_art_${tag}_${i}`, makeArticle(30_000 + i, authorId, categories, "tx")))).changes,
        (await t.run("UPDATE articles SET views = ?, version = version + 1, updated_at = ? WHERE id = ?", 9000 + i, iso(), target)).changes,
        (await t.run("DELETE FROM scratch WHERE id = ?", scratchIds[i] ?? "")).changes,
      ])();
      localSamples.push(now() - t0);
      await a.push();
      const ms = now() - t0;
      check(changes.length === 4 && changes.every((c) => c === 1), `tx ${i} expected 4 affected rows, got ${changes.join(",")}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
    localSamples.length = 0;
    const samples: number[] = [];
    for (let i = 0; i < w.txCount; i++) {
      samples.push(await runTx(i));
    }
    return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, txMs: round(sum(samples), 2), localMeanMs: round(mean(localSamples), 3), mode: "local transactionAsync + push()" });
  });
}

async function replicationBenchmarks(a: Database, b: Database, wl: CompWorkload, tag: string, sink: RowSink): Promise<void> {
  const { causalReads, bidirectional } = wl.replication;
  const insertOrder = (db: Database, id: string, origin: string, amount: number) =>
    db.run("INSERT INTO repl_orders (id, code, origin, amount) VALUES (?, ?, ?, ?)", id, id, origin, amount);
  const readOrder = (db: Database, id: string): Promise<SqlRow> => db.get("SELECT code, origin FROM repl_orders WHERE id = ?", id);
  await a.push();
  await b.pull();
  await a.pull();
  await warm(WARMUP_RUNS, async (k) => {
    await insertOrder(a, `repl_warm_${tag}_${k}`, "replica-a", k);
    await a.push();
    await b.pull();
  });

  await sink.run("replication", "repl_causal_read", async () => {
    const samples: number[] = [];
    const pushSamples: number[] = [];
    const pullSamples: number[] = [];
    const started = now();
    for (let i = 0; i < causalReads; i++) {
      const id = `causal_${tag}_${i}`;
      const t0 = now();
      await insertOrder(a, id, "replica-a", 100 + i);
      const p0 = now();
      await a.push();
      const p1 = now();
      await b.pull();
      const p2 = now();
      const row = await readOrder(b, id);
      samples.push(now() - t0);
      pushSamples.push(p1 - p0);
      pullSamples.push(p2 - p1);
      check(str(row, "code") === id, `replica-b missing ${id} after pull`);
    }
    return latencyRow("replication", "repl_causal_read", samples, now() - started, causalReads, "roundtrips", { mode: "replica-a write+push -> replica-b pull+read", pushMeanMs: round(mean(pushSamples), 3), pullMeanMs: round(mean(pullSamples), 3) });
  });

  await sink.run("replication", "repl_bidirectional", async () => {
    const samples: number[] = [];
    const started = now();
    for (let i = 0; i < bidirectional; i++) {
      const id = `bi_${tag}_${i}`;
      const [writer, reader, origin] = i % 2 === 0 ? ([a, b, "replica-a"] as const) : ([b, a, "replica-b"] as const);
      const t0 = now();
      await insertOrder(writer, id, origin, i);
      await writer.push();
      await reader.pull();
      const row = await readOrder(reader, id);
      samples.push(now() - t0);
      check(str(row, "origin") === origin, `bi ${i} expected origin ${origin}, got ${str(row, "origin")}`);
    }
    return latencyRow("replication", "repl_bidirectional", samples, now() - started, bidirectional, "roundtrips", { mode: "multi-writer embedded replicas via push/pull" });
  });

  await sink.run("replication", "repl_bulk_sync", async () => {
    const samples: number[] = [];
    const localSamples: number[] = [];
    const sentBefore = (await a.stats()).networkSentBytes;
    const recvBefore = (await b.stats()).networkReceivedBytes;
    for (let r = 0; r < BULK_SYNC_RUNS; r++) {
      const prefix = `bulk_sync_${tag}_${r}_`;
      const l0 = now();
      await a.transactionAsync(async (t) => {
        for (let k = 0; k < BULK_SYNC_ROWS; k++) {
          await t.run("INSERT INTO repl_orders (id, code, origin, amount) VALUES (?, ?, 'bulk', ?)", `${prefix}${k}`, `${prefix}${k}`, k);
        }
      })();
      localSamples.push(now() - l0);
      const t0 = now();
      await a.push();
      await b.pull();
      samples.push(now() - t0);
      const count = num(await b.get("SELECT COUNT(*) AS n FROM repl_orders WHERE id >= ? AND id < ?", prefix, `${prefix}~`), "n");
      check(count === BULK_SYNC_ROWS, `replica-b saw ${count}/${BULK_SYNC_ROWS} rows after bulk sync ${r}`);
    }
    const sentBytes = (await a.stats()).networkSentBytes - sentBefore;
    const recvBytes = (await b.stats()).networkReceivedBytes - recvBefore;
    return seqRow("replication", "repl_bulk_sync", samples, BULK_SYNC_ROWS * BULK_SYNC_RUNS, "rows", { runs: BULK_SYNC_RUNS, rowsPerRun: BULK_SYNC_ROWS, localTxMeanMs: round(mean(localSamples), 3), pushedBytes: sentBytes, pulledBytes: recvBytes, mode: "replica-a push() + replica-b pull()" }, sentBytes + recvBytes);
  });
}


const SKIPPED: readonly (readonly [string, string, string])[] = [
  ["realtime", "live_query_e2e", "live queries"],
  ["realtime", "sse_change_stream", "change stream / SSE feed"],
  ["backups", "backup_create", "backup API"],
  ["backups", "backup_restore", "restore API"],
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

export async function runTursoSync(workload: CompWorkload, cacheDir: string): Promise<CompRunnerReport> {
  const startedAt = new Date().toISOString();
  const sink = new RowSink({ engine: `tursodb ${TURSO_VERSION} --sync-server`, client: `@tursodatabase/sync ${TURSO_VERSION}` });
  const tag = randomBytes(3).toString("hex");
  fs.mkdirSync(cacheDir, { recursive: true });
  const replicas: Database[] = [];
  try {
    const tursodbBin = await ensureBinary(cacheDir, "tursodb", TURSO_URL, TURSO_SHA256, extractTursodb);
    await withStack("tursosync", async (stack, trackDir) => {
      const tmpDir = trackDir(fs.mkdtempSync(path.join(os.tmpdir(), "tsb-tursosync-")));
      const dataDir = path.join(tmpDir, "server");
      for (const dir of [dataDir, path.join(tmpDir, "a"), path.join(tmpDir, "b")]) {
        fs.mkdirSync(dir, { recursive: true });
      }
      try {
        const port = await freePort();
        const serverArgs = ["--experimental-index-method", "/data/primary.db", "--sync-server", "0.0.0.0:8080"];
        stack.runDetached("server", ["-p", `127.0.0.1:${port}:8080`, "-v", `${tursodbBin}:/usr/local/bin/tursodb:ro`, "-v", `${dataDir}:/data`, SERVER_IMAGE, "tursodb", ...serverArgs]);
        const url = `http://127.0.0.1:${port}`;
        await waitFor("tursodb sync server", 60_000, async () => {
          const res = await fetch(`${url}/info`, { signal: AbortSignal.timeout(2000) });
          await res.arrayBuffer();
          return res.status > 0;
        }).catch((e: unknown) => {
          throw new Error(`${e instanceof Error ? e.message : String(e)}\n${stack.logs("server")}`);
        });
        const a = await connect({ path: path.join(tmpDir, "a", "replica-a.db"), url, clientName: "replica-a", experimental: ["index_method"] });
        replicas.push(a);
        const b = await connect({ path: path.join(tmpDir, "b", "replica-b.db"), url, clientName: "replica-b", experimental: ["index_method"] });
        replicas.push(b);
        await a.exec("PRAGMA foreign_keys = ON");
        check(num(await a.get("PRAGMA foreign_keys"), "foreign_keys") === 1, "foreign keys are not enforced on replica-a");
        await a.exec(SCHEMA);
        await a.push();
        await b.pull();
        check(str(await b.get("SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'repl_orders'"), "name") === "repl_orders", "schema did not reach replica-b");
        for (let k = 0; k < 10; k++) {
          await a.get("SELECT id FROM articles WHERE category = 'warmup' LIMIT 1");
          await b.get("SELECT id FROM repl_orders LIMIT 1");
        }
        const ids = await docBenchmarks(a, workload.docs, workload.categories, tag, sink);
        await queryBenchmarks(a, workload.docs, workload.categories, sink);
        await txBenchmarks(a, workload.docs, workload.categories, tag, ids, sink);
        await replicationBenchmarks(a, b, workload, tag, sink);
      } finally {
        for (const db of replicas.splice(0)) {
          await db.close().catch(() => undefined);
        }
      }
    });
  } catch (error) {
    await sink.run("setup", "setup", () => Promise.reject(error));
  }
  sink.skip("replication", "repl_embedded_sync", "every Turso Sync client is an embedded replica; covered by repl_causal_read");
  for (const [feature, name, what] of SKIPPED) {
    sink.skip(feature, name, `Turso Sync has no native ${what}`);
  }
  return { sdk: SDK, runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: sink.rows };
}

if (import.meta.main) {
  runCli(["--competitors", "turso-sync", ...process.argv.slice(2)], { "turso-sync": runTursoSync });
}
