import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import pg from "pg";
import { check, makeArticle, now, percentile, round, sleep, type ArticleSeed, type CompRunnerReport, type CompWorkload } from "./common.ts";
import { freePort, waitFor } from "./docker.ts";
import { makeLargeDoc, mean, RowSink, runCli, runtimeInfo, seqRow, splitEvenly, sum, timed, wallRow, warm, WARMUP_RUNS, withStack } from "./run-competitors.ts";

const IMAGE = "postgres:18-alpine";
const PASSWORD = "bench";
const ARTICLE_COLS = "id, title, body, category, score, views, published, rating, author_id, version";

const SCHEMA = `
CREATE TABLE authors (id TEXT PRIMARY KEY DEFAULT gen_random_uuid()::text, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, region TEXT NOT NULL);
CREATE TABLE articles (
  id TEXT PRIMARY KEY DEFAULT gen_random_uuid()::text,
  title TEXT NOT NULL,
  body TEXT NOT NULL,
  category TEXT NOT NULL,
  score INT NOT NULL,
  views INT,
  published BOOLEAN NOT NULL,
  rating DOUBLE PRECISION,
  author_id TEXT NOT NULL REFERENCES authors(id),
  version INT NOT NULL DEFAULT 1,
  tsv TSVECTOR GENERATED ALWAYS AS (to_tsvector('english', title || ' ' || body)) STORED
);
CREATE INDEX articles_tsv_idx ON articles USING GIN (tsv);
CREATE INDEX articles_category_score_idx ON articles (category, score);
CREATE INDEX articles_author_idx ON articles (author_id);
CREATE TABLE scratch (id TEXT PRIMARY KEY DEFAULT gen_random_uuid()::text, payload JSONB NOT NULL, version INT NOT NULL DEFAULT 1);
CREATE INDEX scratch_payload_idx ON scratch USING GIN (payload jsonb_path_ops);
CREATE TABLE repl_orders (id TEXT PRIMARY KEY DEFAULT gen_random_uuid()::text, code TEXT NOT NULL, origin TEXT NOT NULL, amount INT NOT NULL);
`;

const REPL_SCRIPT = `#!/bin/sh
set -e
echo "host replication all all scram-sha-256" >> "$PGDATA/pg_hba.conf"
`;

type Queryable = pg.Pool | pg.PoolClient | pg.Client;

const articleValues = (a: ArticleSeed): unknown[] => [a.title, a.body, a.category, a.score, a.views, a.published, a.rating, a.author_id];

async function insertArticles(db: Queryable, docs: readonly ArticleSeed[]): Promise<string[]> {
  const params: unknown[] = [];
  const tuples = docs.map((d, i) => {
    params.push(...articleValues(d));
    const b = i * 8;
    return `($${b + 1},$${b + 2},$${b + 3},$${b + 4},$${b + 5},$${b + 6},$${b + 7},$${b + 8})`;
  });
  const res = await db.query<{ id: string }>(
    `INSERT INTO articles (title, body, category, score, views, published, rating, author_id) VALUES ${tuples.join(",")} RETURNING id`,
    params,
  );
  return res.rows.map((r) => r.id);
}

function pgCode(error: unknown): string {
  return typeof error === "object" && error !== null && "code" in error ? String((error as { code: unknown }).code) : "";
}

async function expectPgError(fn: () => Promise<unknown>, code: string, label: string): Promise<number> {
  const t0 = now();
  try {
    await fn();
  } catch (error) {
    const ms = now() - t0;
    check(pgCode(error) === code, `${label}: expected ${code}, got ${pgCode(error)} ${error instanceof Error ? error.message : ""}`);
    return ms;
  }
  throw new Error(`${label}: expected ${code} but statement succeeded`);
}

export async function runPostgres(workload: CompWorkload, _cacheDir: string): Promise<CompRunnerReport> {
  const startedAt = new Date().toISOString();
  return withStack("pg", async (stack, trackDir) => {
    const initDir = trackDir(fs.mkdtempSync(path.join(os.tmpdir(), "tsb-pg-")));
    const scriptPath = path.join(initDir, "00-repl.sh");
    fs.writeFileSync(scriptPath, REPL_SCRIPT);
    fs.chmodSync(scriptPath, 0o755);
    fs.chmodSync(initDir, 0o755);
    const pPort = await freePort();
    const rPort = await freePort();
    const primaryName = stack.runDetached("primary", [
      "-p", `127.0.0.1:${pPort}:5432`,
      "--tmpfs", "/var/lib/postgresql:rw,size=1g",
      "-e", `POSTGRES_PASSWORD=${PASSWORD}`,
      "-v", `${scriptPath}:/docker-entrypoint-initdb.d/00-repl.sh:ro`,
      IMAGE, "postgres", "-c", "wal_level=replica", "-c", "max_wal_senders=10",
    ]);
    stack.runDetached("replica", [
      "-p", `127.0.0.1:${rPort}:5432`,
      "--tmpfs", "/var/lib/postgresql:rw,size=1g",
      "-e", `PGPASSWORD=${PASSWORD}`,
      "--entrypoint", "sh",
      IMAGE, "-c",
      `until pg_basebackup -h ${primaryName} -U postgres -D "$PGDATA" -R -X stream -c fast; do rm -rf "$PGDATA"; sleep 1; done; chown -R postgres:postgres /var/lib/postgresql; exec docker-entrypoint.sh postgres`,
    ]);
    const conn = (port: number): pg.ClientConfig => ({ host: "127.0.0.1", port, user: "postgres", password: PASSWORD, database: "postgres" });
    const probe = async (port: number, sql: string): Promise<unknown> => {
      const c = new pg.Client({ ...conn(port), connectionTimeoutMillis: 2000 });
      await c.connect();
      try {
        return (await c.query(sql)).rows[0];
      } finally {
        await c.end();
      }
    };
    try {
      await waitFor("postgres primary", 90_000, async () => (await probe(pPort, "SELECT 1 AS ok")) !== undefined);
      await waitFor("postgres streaming replica", 120_000, async () => {
        const row = (await probe(rPort, "SELECT pg_is_in_recovery() AS r")) as { r?: boolean } | undefined;
        return row?.r === true;
      });
    } catch (error) {
      throw new Error(`${error instanceof Error ? error.message : String(error)}\nprimary: ${stack.logs("primary")}\nreplica: ${stack.logs("replica")}`);
    }
    const pool = new pg.Pool({ ...conn(pPort), max: Math.max(32, workload.docs.concurrentWorkers) });
    const replica = new pg.Client(conn(rPort));
    await replica.connect();
    try {
      return await benchmark(workload, pool, replica, startedAt);
    } finally {
      await replica.end().catch(() => undefined);
      await pool.end().catch(() => undefined);
    }
  });
}

async function benchmark(workload: CompWorkload, pool: pg.Pool, replica: pg.Client, startedAt: string): Promise<CompRunnerReport> {
  const w = workload.docs;
  const categories = workload.categories;
  const version = String(((await pool.query<{ v: string }>("SELECT current_setting('server_version') AS v")).rows[0]?.v ?? "unknown"));
  const sink = new RowSink({ server: `postgres ${version}` });
  console.log(`postgres ${version} primary + streaming replica (${IMAGE})`);
  await pool.query(SCHEMA);
  const authorIds: string[] = [];
  const authorEmails: string[] = [];
  for (let i = 0; i < 10; i++) {
    const email = `author-${i}@example.com`;
    const res = await pool.query<{ id: string }>("INSERT INTO authors (name, email, region) VALUES ($1, $2, $3) RETURNING id", [`Author ${i}`, email, i % 2 === 0 ? "gru" : "fra"]);
    authorIds.push(res.rows[0]?.id ?? "");
    authorEmails.push(email);
  }
  const authorAt = (i: number): string => authorIds[i % authorIds.length] ?? "";
  const ids: string[] = [];

  await sink.run("doc_api", "doc_insert", async () => {
    await warm(WARMUP_RUNS, (k) => insertArticles(pool, [makeArticle(k, authorAt(k), categories, "warmup")]));
    const samples: number[] = [];
    for (let i = 0; i < w.insert; i++) {
      const { value, ms } = await timed(() => insertArticles(pool, [makeArticle(i, authorAt(i), categories)]));
      samples.push(ms);
      ids.push(value[0] ?? "");
    }
    return seqRow("doc_api", "doc_insert", samples, w.insert, "docs", { statement: "INSERT RETURNING" });
  });
  check(ids.length > 0, "doc_insert produced no rows");

  const getInclude = (id: string) =>
    pool.query<{ id: string; author: { id: string } | null }>(
      `SELECT a.id, a.title, a.body, a.category, a.score, a.views, a.published, a.rating, a.author_id, a.version, row_to_json(au) AS author FROM articles a JOIN authors au ON au.id = a.author_id WHERE a.id = $1`,
      [id],
    );
  await sink.run("doc_api", "doc_get_include", async () => {
    await warm(WARMUP_RUNS, (k) => getInclude(ids[k % ids.length] ?? ""));
    const samples: number[] = [];
    for (let i = 0; i < w.getInclude; i++) {
      const id = ids[i % ids.length] ?? "";
      const { value, ms } = await timed(() => getInclude(id));
      samples.push(ms);
      check(value.rows[0]?.id === id && value.rows[0]?.author !== null, `join get ${id}`);
    }
    return seqRow("doc_api", "doc_get_include", samples, w.getInclude, "reads", { include: "sql_join" });
  });

  await sink.run("doc_api", "doc_update_cas", async () => {
    const casUpdate = async (i: number): Promise<number> => {
      const id = ids[i % ids.length] ?? "";
      const current = (await pool.query<{ version: number }>("SELECT version FROM articles WHERE id = $1", [id])).rows[0];
      check(current !== undefined, `cas read ${id}`);
      const { value, ms } = await timed(() =>
        pool.query<{ views: number; rating: number | null }>(
          "UPDATE articles SET views = $3, rating = NULL, version = version + 1 WHERE id = $1 AND version = $2 RETURNING views, rating",
          [id, current?.version ?? 0, 1000 + i],
        ),
      );
      check(value.rowCount === 1 && value.rows[0]?.views === 1000 + i && value.rows[0]?.rating === null, `cas update ${id}`);
      return ms;
    };
    await warm(WARMUP_RUNS, (k) => casUpdate(w.updateCas + k));
    const samples: number[] = [];
    for (let i = 0; i < w.updateCas; i++) {
      samples.push(await casUpdate(i));
    }
    return seqRow("doc_api", "doc_update_cas", samples, w.updateCas, "updates", { cas: "version_column" });
  });

  await sink.run("doc_api", "doc_cas_contention", async () => {
    const counterId = (await pool.query<{ id: string }>(`INSERT INTO scratch (payload) VALUES ('{"kind":"counter","counter":0}') RETURNING id`)).rows[0]?.id ?? "";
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
            const cur = (await pool.query<{ c: number; version: number }>("SELECT (payload->>'counter')::int AS c, version FROM scratch WHERE id = $1", [counterId])).rows[0];
            const res = await pool.query(
              "UPDATE scratch SET payload = jsonb_set(payload, '{counter}', to_jsonb($3::int)), version = version + 1 WHERE id = $1 AND version = $2",
              [counterId, cur?.version ?? 0, (cur?.c ?? 0) + 1],
            );
            if (res.rowCount === 1) {
              break;
            }
            retries++;
          }
          samples.push(now() - t0);
        }
      }),
    );
    const wallMs = now() - started;
    const final = (await pool.query<{ c: number }>("SELECT (payload->>'counter')::int AS c FROM scratch WHERE id = $1", [counterId])).rows[0]?.c ?? -1;
    check(final === w.casContentionOps, `counter final ${final}, expected ${w.casContentionOps}`);
    return wallRow("doc_api", "doc_cas_contention", samples, wallMs, w.casContentionOps, "increments", { workers: shares.length, retries, finalValue: final });
  });

  await sink.run("doc_api", "doc_constraints", async () => {
    const runs = Math.max(5, Math.floor(w.insert / 10));
    const uniqueSamples: number[] = [];
    const fkSamples: number[] = [];
    for (let i = 0; i < runs; i++) {
      const email = authorEmails[i % authorEmails.length] ?? "";
      uniqueSamples.push(await expectPgError(() => pool.query("INSERT INTO authors (name, email, region) VALUES ($1, $2, 'gru')", [`Dup ${i}`, email]), "23505", `dup email ${i}`));
      fkSamples.push(await expectPgError(() => insertArticles(pool, [makeArticle(i, `missing_author_${i}`, categories, "orphan")]), "23503", `orphan ${i}`));
    }
    const su = [...uniqueSamples].sort((a, b) => a - b);
    const sf = [...fkSamples].sort((a, b) => a - b);
    return seqRow("doc_api", "doc_constraints", [...uniqueSamples, ...fkSamples], runs * 2, "rejects", {
      uniqueRejects: runs,
      fkRejects: runs,
      uniqueP50Ms: round(percentile(su, 50), 3),
      fkP50Ms: round(percentile(sf, 50), 3),
    });
  });

  await sink.run("doc_api", "doc_large_select", async () => {
    const doc = makeLargeDoc(0, w.largeDocBytes);
    const docBytes = Buffer.byteLength(JSON.stringify(doc), "utf8");
    const inserted = await timed(() => pool.query<{ id: string }>("INSERT INTO scratch (payload) VALUES ($1) RETURNING id", [JSON.stringify(doc)]));
    const id = inserted.value.rows[0]?.id ?? "";
    const full = () => pool.query<{ payload: { chunks: unknown[] } }>("SELECT payload FROM scratch WHERE id = $1", [id]);
    const projected = () => pool.query<{ kind: string; owner: string }>("SELECT payload->>'kind' AS kind, payload->>'owner' AS owner FROM scratch WHERE id = $1", [id]);
    await warm(WARMUP_RUNS, () => full());
    const fullSamples: number[] = [];
    const selectSamples: number[] = [];
    let selectBytes = 0;
    for (let r = 0; r < w.largeDocRuns; r++) {
      const f = await timed(full);
      fullSamples.push(f.ms);
      check(f.value.rows[0]?.payload.chunks.length === (doc["chunks"] as unknown[]).length, `large full read ${r}`);
      const p = await timed(projected);
      selectSamples.push(p.ms);
      check(p.value.rows[0]?.owner === "owner-0", `projection ${r}`);
      selectBytes = Buffer.byteLength(JSON.stringify(p.value.rows[0]), "utf8");
    }
    const ss = [...selectSamples].sort((a, b) => a - b);
    return seqRow("doc_api", "doc_large_select", fullSamples, w.largeDocRuns, "reads", {
      docBytes,
      selectBytes,
      insertMs: round(inserted.ms, 3),
      selectP50Ms: round(percentile(ss, 50), 3),
      selectMeanMs: round(mean(selectSamples), 3),
      fullVsSelect: round(mean(fullSamples) / Math.max(mean(selectSamples), 1e-6), 2),
      storage: "jsonb",
    }, docBytes * w.largeDocRuns);
  });

  await sink.run("doc_api", "doc_upsert_delete", async () => {
    const cycle = async (i: number): Promise<number> => {
      const a = makeArticle(i, authorAt(i), categories, "ephemeral");
      const t0 = now();
      const up = await pool.query<{ version: number }>(
        `INSERT INTO articles (id, title, body, category, score, views, published, rating, author_id) VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9)
         ON CONFLICT (id) DO UPDATE SET title = EXCLUDED.title, body = EXCLUDED.body, category = EXCLUDED.category, score = EXCLUDED.score,
         views = EXCLUDED.views, published = EXCLUDED.published, rating = EXCLUDED.rating, author_id = EXCLUDED.author_id, version = articles.version + 1
         RETURNING version`,
        [`upsert_${i}`, ...articleValues(a)],
      );
      const del = await pool.query("DELETE FROM articles WHERE id = $1 AND version = $2", [`upsert_${i}`, up.rows[0]?.version ?? 0]);
      check(del.rowCount === 1, `cas delete ${i}`);
      return now() - t0;
    };
    await warm(WARMUP_RUNS, (k) => cycle(w.upsertDelete + k));
    const samples: number[] = [];
    for (let i = 0; i < w.upsertDelete; i++) {
      samples.push(await cycle(i));
    }
    return seqRow("doc_api", "doc_upsert_delete", samples, w.upsertDelete, "cycles", { semantics: "on_conflict_upsert+cas_delete" });
  });

  await sink.run("doc_api", "doc_concurrent_rw", async () => {
    const shares = splitEvenly(w.concurrentTotal, w.concurrentWorkers);
    const perWorker = 4;
    const seeded = await insertArticles(pool, Array.from({ length: shares.length * perWorker }, (_, k) => ({ ...makeArticle(40_000 + k, authorAt(k), categories, "concurrent"), views: 0 })));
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
            const row = (await pool.query<{ views: number }>("SELECT views FROM articles WHERE id = $1", [id])).rows[0];
            samples.push(now() - t0);
            check(row?.views === last.get(id), `worker ${worker} read ${row?.views ?? "null"}`);
            reads++;
          } else {
            const value = 5000 + worker * 1000 + j;
            await pool.query("UPDATE articles SET views = $2, version = version + 1 WHERE id = $1", [id, value]);
            samples.push(now() - t0);
            last.set(id, value);
            writes++;
          }
        }
      }),
    );
    const wallMs = now() - started;
    return wallRow("doc_api", "doc_concurrent_rw", samples, wallMs, w.concurrentTotal, "ops", { workers: shares.length, reads, writes, poolSize: 32 });
  });

  await sink.run("doc_api", "bulk_insert", async () => {
    const samples: number[] = [];
    for (let b = 0; b < w.bulkBatches; b++) {
      const docs = Array.from({ length: w.bulkBatchSize }, (_, k) => makeArticle(10_000 + b * w.bulkBatchSize + k, authorAt(k), categories, "bulk"));
      const { value, ms } = await timed(() => insertArticles(pool, docs));
      samples.push(ms);
      check(value.length === w.bulkBatchSize, `bulk batch ${b}`);
    }
    return seqRow("doc_api", "bulk_insert", samples, w.bulkBatches * w.bulkBatchSize, "docs", { batches: w.bulkBatches, batchSize: w.bulkBatchSize, statement: "multi_row_values" });
  });

  const bulkRounds = 3;
  const seedBulk = async (category: string, offset: number): Promise<void> => {
    const docs = Array.from({ length: w.bulkUpdateDeleteCount }, (_, k) => makeArticle(offset + k, authorAt(k), categories, category));
    for (let s = 0; s < docs.length; s += 250) {
      await insertArticles(pool, docs.slice(s, s + 250));
    }
  };
  await sink.run("doc_api", "bulk_update", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_upd_${r}`;
      await seedBulk(category, 20_000 + r * 1000);
      const { value, ms } = await timed(() => pool.query("UPDATE articles SET views = $2, version = version + 1 WHERE category = $1", [category, 777 + r]));
      samples.push(ms);
      check(value.rowCount === w.bulkUpdateDeleteCount, `bulk update ${r} affected ${value.rowCount}`);
      await pool.query("DELETE FROM articles WHERE category = $1", [category]);
    }
    return seqRow("doc_api", "bulk_update", samples, bulkRounds * w.bulkUpdateDeleteCount, "docs", { rounds: bulkRounds });
  });
  await sink.run("doc_api", "bulk_delete", async () => {
    const samples: number[] = [];
    for (let r = 0; r < bulkRounds; r++) {
      const category = `bulk_del_${r}`;
      await seedBulk(category, 25_000 + r * 1000);
      const { value, ms } = await timed(() => pool.query("DELETE FROM articles WHERE category = $1", [category]));
      samples.push(ms);
      check(value.rowCount === w.bulkUpdateDeleteCount, `bulk delete ${r} affected ${value.rowCount}`);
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
      const { value: ndjson, ms } = await timed(async () => {
        const res = await pool.query<{ j: string }>(`SELECT row_to_json(t)::text AS j FROM (SELECT ${ARTICLE_COLS} FROM articles WHERE category = 'bulk' ORDER BY id LIMIT $1) t`, [w.exportLimit]);
        return res.rows.map((x) => x.j).join("\n");
      });
      samples.push(ms);
      const n = ndjson.split("\n").filter((l) => l.length > 0).length;
      check(n === expected, `export ${r} returned ${n}`);
      lines += n;
      bytes += Buffer.byteLength(ndjson, "utf8");
    }
    return seqRow("doc_api", "collection_export", samples, lines, "docs", { runs, bytes, mode: "row_to_json_client_join" }, bytes);
  });

  await sink.run("doc_api", "schema_evolve", async () => {
    const added = await timed(() => pool.query("ALTER TABLE articles ADD COLUMN evo INT CHECK (evo >= 0)"));
    const indexed = await timed(() => pool.query("CREATE INDEX articles_evo_idx ON articles (evo, score)"));
    const populated = await timed(() => pool.query("UPDATE articles SET evo = 7 WHERE category = 'bulk'"));
    const expected = w.bulkBatches * w.bulkBatchSize;
    check(populated.value.rowCount === expected, `populate affected ${populated.value.rowCount}`);
    const querySamples: number[] = [];
    for (let q = 0; q < 5; q++) {
      const { value, ms } = await timed(() => pool.query<{ evo: number }>("SELECT evo FROM articles WHERE evo = 7 AND score >= 0 ORDER BY score DESC LIMIT 50"));
      querySamples.push(ms);
      check(value.rows.length === Math.min(50, expected) && value.rows.every((r) => r.evo === 7), `evo query ${q}`);
    }
    return seqRow("doc_api", "schema_evolve", [added.ms, indexed.ms], 2, "ddl", {
      addFieldMs: round(added.ms, 3),
      createIndexMs: round(indexed.ms, 3),
      populateMs: round(populated.ms, 3),
      queryMeanMs: round(mean(querySamples), 3),
      docs: expected,
    });
  });

  await sink.run("query_search", "query_filtered_sort", async () => {
    const run = (i: number) =>
      pool.query(
        `SELECT a.id, a.title, a.category, a.score, a.views, row_to_json(au) AS author FROM articles a JOIN authors au ON au.id = a.author_id
         WHERE a.category = $1 AND a.score >= $2 ORDER BY a.score DESC LIMIT $3`,
        [`cat-${i % categories}`, i % 50, w.queryLimit],
      );
    await warm(WARMUP_RUNS, (k) => run(k));
    const samples: number[] = [];
    let rows = 0;
    for (let i = 0; i < w.queryCount; i++) {
      const { value, ms } = await timed(() => run(i));
      samples.push(ms);
      rows += value.rows.length;
    }
    check(rows > 0, "filtered queries returned no rows");
    return seqRow("query_search", "query_filtered_sort", samples, w.queryCount, "queries", { rows, include: "sql_join" });
  });

  await sink.run("query_search", "query_complex_filters", async () => {
    const terms = ["SQLITE", "Causal", "ZSTD", "Bm25", "TRANSACTIONS", "webhook"];
    const samples: number[] = [];
    let hits = 0;
    const run = (i: number) => {
      const term = terms[i % terms.length] ?? "sqlite";
      const cats = [0, 1, 2, 3].map((k) => `cat-${(i + k) % categories}`);
      return {
        term,
        cats,
        promise: pool.query<{ id: string; category: string; title: string; score: number; views: number | null; published: boolean }>(
          `SELECT id, category, title, score, views, published FROM articles
           WHERE category = ANY($1) AND title ILIKE $2 AND (score >= 500 OR views < 25) AND NOT (published = false)
           ORDER BY score DESC LIMIT $3`,
          [cats, `%${term}%`, w.queryLimit],
        ),
      };
    };
    await warm(WARMUP_RUNS, (k) => run(k).promise);
    for (let i = 0; i < w.complexFilterCount; i++) {
      const t0 = now();
      const q = run(i);
      const res = await q.promise;
      samples.push(now() - t0);
      for (const d of res.rows) {
        check(q.cats.includes(d.category) && d.title.toLowerCase().includes(q.term.toLowerCase()) && (d.score >= 500 || (d.views ?? 0) < 25) && d.published, `complex ${i} row ${d.id}`);
      }
      hits += res.rows.length;
    }
    check(hits > 0, "complex filters returned no rows");
    return seqRow("query_search", "query_complex_filters", samples, w.complexFilterCount, "queries", { hits });
  });

  await sink.run("query_search", "query_cursor_stream", async () => {
    const expected = w.bulkBatches * w.bulkBatchSize;
    const samples: number[] = [];
    let seen = 0;
    let pages = 0;
    let after = "";
    const started = now();
    for (;;) {
      const t0 = now();
      const res = await pool.query<{ id: string }>(`SELECT ${ARTICLE_COLS} FROM articles WHERE category = 'bulk' AND id > $1 ORDER BY id LIMIT $2`, [after, w.cursorPageSize]);
      samples.push(now() - t0);
      if (res.rows.length === 0) {
        break;
      }
      seen += res.rows.length;
      pages++;
      after = res.rows[res.rows.length - 1]?.id ?? "";
      if (res.rows.length < w.cursorPageSize) {
        break;
      }
    }
    const wallMs = now() - started;
    check(seen === expected, `cursor saw ${seen}, expected ${expected}`);
    return wallRow("query_search", "query_cursor_stream", samples, wallMs, seen, "docs", { pages, limit: w.cursorPageSize, mode: "keyset_pagination" });
  });

  await sink.run("query_search", "search_bm25", async () => {
    const terms = ["distributed sqlite", "causal consistency", "zstd cold tiering", "bm25 search indexing", "atomic transactions"];
    const run = (i: number) =>
      pool.query(
        `SELECT id, title, ts_rank_cd(tsv, q) AS rank FROM articles, plainto_tsquery('english', $1) q WHERE tsv @@ q AND published ORDER BY rank DESC LIMIT 15`,
        [terms[i % terms.length] ?? "sqlite"],
      );
    await warm(WARMUP_RUNS, (k) => run(k));
    const samples: number[] = [];
    let hits = 0;
    for (let i = 0; i < w.searchCount; i++) {
      const { value, ms } = await timed(() => run(i));
      samples.push(ms);
      check(value.rows.length > 0, `search ${i} returned 0 hits`);
      hits += value.rows.length;
    }
    return seqRow("query_search", "search_bm25", samples, w.searchCount, "searches", { hits, engine: "tsvector_ts_rank_cd", ranking: "cover_density_not_bm25" });
  });

  await sink.run("query_search", "aggregate_groupby", async () => {
    const run = () =>
      pool.query("SELECT category, count(*) AS docs, sum(views) AS total_views, avg(score) AS avg_score, max(score) AS max_score FROM articles WHERE published GROUP BY category");
    await warm(WARMUP_RUNS, run);
    const samples: number[] = [];
    let groups = 0;
    for (let i = 0; i < w.aggregateCount; i++) {
      const { value, ms } = await timed(run);
      samples.push(ms);
      groups = value.rows.length;
      check(groups > 0, "aggregate returned 0 groups");
    }
    return seqRow("query_search", "aggregate_groupby", samples, w.aggregateCount, "aggs", { groups });
  });

  await sink.run("transactions", "tx_multi_collection", async () => {
    const total = w.txCount + WARMUP_RUNS;
    const scratchIds = (await pool.query<{ id: string }>(`INSERT INTO scratch (payload) SELECT jsonb_build_object('step', g) FROM generate_series(1, $1) g RETURNING id`, [total])).rows.map((r) => r.id);
    check(scratchIds.length === total, "tx scratch seed");
    const client = await pool.connect();
    try {
      const runTx = async (i: number): Promise<number> => {
        const authorId = `tx_author_${i}`;
        const a = makeArticle(30_000 + i, authorId, categories, "tx");
        const t0 = now();
        await client.query("BEGIN");
        try {
          await client.query("INSERT INTO authors (id, name, email, region) VALUES ($1, $2, $3, 'gru') ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, email = EXCLUDED.email", [authorId, `Tx Author ${i}`, `tx-${i}@example.com`]);
          await insertArticles(client, [a]);
          const upd = await client.query("UPDATE articles SET views = $2, version = version + 1 WHERE id = $1", [ids[i % ids.length] ?? "", 9000 + i]);
          const del = await client.query("DELETE FROM scratch WHERE id = $1", [scratchIds[i] ?? ""]);
          check(upd.rowCount === 1 && del.rowCount === 1, `tx ${i} affected rows`);
          await client.query("COMMIT");
        } catch (error) {
          await client.query("ROLLBACK");
          throw error;
        }
        return now() - t0;
      };
      await warm(WARMUP_RUNS, (k) => runTx(w.txCount + k));
      const samples: number[] = [];
      for (let i = 0; i < w.txCount; i++) {
        samples.push(await runTx(i));
      }
      return seqRow("transactions", "tx_multi_collection", samples, w.txCount, "txs", { opsPerTx: 4, roundTrips: 6, txMs: round(sum(samples), 2), mode: "interactive_begin_commit" });
    } finally {
      client.release();
    }
  });

  await sink.run("replication", "repl_causal_read", async () => {
    const count = workload.replication.causalReads;
    const samples: number[] = [];
    let polls = 0;
    const started = now();
    for (let i = 0; i < count; i++) {
      const t0 = now();
      const id = (await pool.query<{ id: string }>("INSERT INTO repl_orders (code, origin, amount) VALUES ($1, 'primary', $2) RETURNING id", [`p-${i}`, 100 + i])).rows[0]?.id ?? "";
      for (;;) {
        check(now() - t0 < workload.replication.timeoutMs, `replica never saw ${id}`);
        polls++;
        const row = (await replica.query<{ code: string }>("SELECT code FROM repl_orders WHERE id = $1", [id])).rows[0];
        if (row !== undefined) {
          check(row.code === `p-${i}`, `replica mismatch ${row.code}`);
          break;
        }
        await sleep(1);
      }
      samples.push(now() - t0);
    }
    return latencyRowFor(samples, now() - started, count, polls);
  });

  sink.skip("realtime", "sse_change_stream", "no native change feed; LISTEN/NOTIFY needs hand-written triggers");
  sink.skip("backups", "backup_create", "no in-database backup API (pg_dump/pg_basebackup are external tools)");
  sink.skip("storage", "tiering_evict", "no native cold-tier eviction");
  sink.skip("files", "files_upload_small", "no native file storage API");
  sink.skip("platform", "auth_login", "no application auth API (database roles only)");

  return { sdk: "postgres", runtime: runtimeInfo(), startedAt, finishedAt: new Date().toISOString(), benchmarks: sink.rows };
}

function latencyRowFor(samples: readonly number[], wallMs: number, count: number, polls: number) {
  return wallRow("replication", "repl_causal_read", samples, wallMs, count, "roundtrips", {
    mode: "async_streaming_replica_poll",
    meanPollsPerRead: round(polls / Math.max(count, 1), 2),
  });
}

if (import.meta.main) {
  runCli(["--competitors", "postgres", ...process.argv.slice(2)], { postgres: runPostgres });
}
