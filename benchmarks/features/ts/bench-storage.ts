import { createHash, randomBytes } from "node:crypto";
import type { EvictDatabaseResponse } from "@terrascale/sdk";
import type { FeatureBenchRow } from "../lib/report.ts";
import {
  check,
  createRunner,
  ensureCollections,
  mean,
  must,
  now,
  round,
  seqRow,
  sleep,
  splitEvenly,
  sum,
  timed,
  waitUntil,
  wallRow,
  warm,
  type BenchClients,
  type BenchEnv,
} from "./common.ts";
import { backupRecordsDef, tieringRecordsDef } from "./schema.ts";

const sha256Hex = (data: Uint8Array): string => createHash("sha256").update(data).digest("hex");

export type StorageSelection = { readonly backups: boolean; readonly tiering: boolean; readonly files: boolean };

type BackupRun = { readonly id: string; readonly marker: string; readonly compressedSha256: string | null };

export async function runStorageBenchmarks(env: BenchEnv, clients: BenchClients, selection: StorageSelection): Promise<FeatureBenchRow[]> {
  const rows: FeatureBenchRow[] = [];
  const runOne = createRunner(rows);
  const s = env.workload.storage;
  const tag = env.runTag;
  const timeoutMs = env.workload.realtime.timeoutMs;

  if (selection.backups) {
    const backupDb = clients.main.db(env.projectId, env.backupDb);
    await ensureCollections(backupDb, [backupRecordsDef]);
    const col = backupDb.collection(backupRecordsDef);
    const memo = "terrascale-backup-payload-segment-".repeat(8);
    for (let offset = 0; offset < s.backupDocs; offset += 200) {
      const batch = Array.from({ length: Math.min(200, s.backupDocs - offset) }, (_, k) => ({
        seq: offset + k,
        bucket: `b-${(offset + k) % 8}`,
        payload: `${memo}${offset + k}`,
      }));
      must(await col.bulkInsert(batch), `seed backup docs ${offset}`);
    }
    const backups: BackupRun[] = [];
    const markersPresent = async (label: string): Promise<Set<string>> => {
      const page = must(await col.list({ where: { bucket: "marker" }, limit: 100, includeTotal: false }), label);
      return new Set(page.items.map((d) => d.data.payload));
    };

    await runOne("backups", "backup_create", async () => {
      const samples: number[] = [];
      const ratios: number[] = [];
      let totalRaw = 0;
      let totalCompressed = 0;
      for (let r = 0; r < s.backupRuns; r++) {
        const marker = `marker-${tag}-${r}`;
        must(await col.insert({ seq: 900_000 + r, bucket: "marker", payload: marker }), `marker ${r}`);
        const { value: info, ms } = await timed(async () => must(await backupDb.createBackup({ label: `bench-${env.sdk}-${tag}-${r}` }), `createBackup ${r}`));
        samples.push(ms);
        check(info.status === "completed", `backup ${r} status ${info.status}`);
        check(info.compressedBytes > 0 && info.rawBytes > 0, `backup ${r} reported empty sizes`);
        backups.push({ id: info.id, marker, compressedSha256: info.compressedSha256 ?? null });
        ratios.push(info.rawBytes / info.compressedBytes);
        totalRaw += info.rawBytes;
        totalCompressed += info.compressedBytes;
      }
      const listed = must(await backupDb.listBackups(), "listBackups");
      check(backups.every((b) => listed.some((l) => l.id === b.id)), "listBackups is missing a created backup");
      const seconds = Math.max(sum(samples) / 1000, 1e-6);
      return seqRow("backups", "backup_create", samples, s.backupRuns, "backups", {
        docs: s.backupDocs,
        rawBytes: totalRaw,
        compressedBytes: totalCompressed,
        compressionRatio: round(mean(ratios), 2),
        compressedMbPerSec: round(totalCompressed / 1048576 / seconds, 2),
      }, totalRaw);
    });

    await runOne("backups", "backup_download", async () => {
      check(backups.length > 0, "no backups available to download");
      const samples: number[] = [];
      let totalBytes = 0;
      for (const backup of backups) {
        const t0 = now();
        const dl = must(await backupDb.downloadBackup(backup.id), `downloadBackup ${backup.id}`);
        const read = await dl.bytes();
        samples.push(now() - t0);
        await dl.close();
        const bytes = must(read, `read backup bytes ${backup.id}`);
        const expected = backup.compressedSha256 ?? dl.sha256;
        check(expected !== null, `backup ${backup.id} exposes no sha256 to verify`);
        const actual = sha256Hex(bytes);
        check(actual === expected?.toLowerCase(), `backup ${backup.id} sha256 ${actual} != ${expected ?? "null"}`);
        check(dl.sha256 === null || dl.sha256.toLowerCase() === actual, `backup ${backup.id} header sha256 mismatch`);
        totalBytes += bytes.byteLength;
      }
      return seqRow("backups", "backup_download", samples, backups.length, "downloads", { bytes: totalBytes, verified: backups.length }, totalBytes);
    });

    await runOne("backups", "backup_restore", async () => {
      check(backups.length > 0, "no backups available to restore");
      const samples: number[] = [];
      let lastEpoch = 0;
      for (let r = 0; r < backups.length; r++) {
        const backup = backups[r];
        if (backup === undefined) {
          continue;
        }
        must(await col.insert({ seq: 990_000 + r, bucket: "post_restore", payload: `mutation-${tag}-${r}` }), `mutate ${r}`);
        const { value: restored, ms } = await timed(async () => must(await backupDb.restoreBackup(backup.id), `restoreBackup ${backup.id}`));
        samples.push(ms);
        check(restored.restoreEpoch > lastEpoch, `restoreEpoch did not advance (${restored.restoreEpoch})`);
        lastEpoch = restored.restoreEpoch;
        const markers = await markersPresent(`markers after restore ${r}`);
        for (let k = 0; k < backups.length; k++) {
          const marker = backups[k]?.marker ?? "";
          check(markers.has(marker) === k <= r, `restore ${r}: marker ${marker} present=${markers.has(marker)}`);
        }
        const postRestore = must(await col.count({ bucket: "post_restore" }), `post_restore count ${r}`);
        check(postRestore === 0, `restore ${r} kept ${postRestore} post-backup docs`);
        const total = must(await col.count(), `count after restore ${r}`);
        check(total === s.backupDocs + r + 1, `restore ${r} expected ${s.backupDocs + r + 1} docs, got ${total}`);
      }
      return seqRow("backups", "backup_restore", samples, backups.length, "restores", { docs: s.backupDocs, restoreEpoch: lastEpoch });
    });

    await runOne("backups", "backup_restore_live_rewind", async () => {
      const target = backups[backups.length - 1];
      check(target !== undefined, "no backup available for live rewind");
      if (target === undefined) {
        throw new Error("no backup available for live rewind");
      }
      const session = backupDb.live();
      const handle = session.query(backupRecordsDef, { where: { bucket: "rewind" }, limit: 50 });
      const samples: number[] = [];
      const restoreCallSamples: number[] = [];
      try {
        await waitUntil(() => handle.get().status === "live", timeoutMs, () => `rewind live handle not live (${handle.get().status})`, 5);
        for (let r = 0; r < s.backupRuns; r++) {
          const doc = must(await col.insert({ seq: 950_000 + r, bucket: "rewind", payload: `rewind-${tag}-${r}` }), `post-backup doc ${r}`);
          await waitUntil(() => handle.get().byId.has(doc.id), timeoutMs, () => `live handle never saw post-backup doc ${r}`);
          const t0 = now();
          must(await backupDb.restoreBackup(target.id), `restore for rewind ${r}`);
          restoreCallSamples.push(now() - t0);
          await waitUntil(
            () => !handle.get().byId.has(doc.id) && handle.get().status === "live",
            timeoutMs,
            () => `live handle did not rewind after restore ${r} (status ${handle.get().status}, rows ${handle.get().items.length})`,
            1,
          );
          samples.push(now() - t0);
          check(handle.get().items.length === 0, `rewind ${r} left ${handle.get().items.length} rows`);
        }
      } finally {
        handle.close();
        session.close();
      }
      return seqRow("backups", "backup_restore_live_rewind", samples, s.backupRuns, "rewinds", {
        restoreCallMeanMs: round(mean(restoreCallSamples), 3),
        liveLagMeanMs: round(mean(samples) - mean(restoreCallSamples), 3),
      });
    });
  }

  if (selection.tiering) {
    const tierDb = clients.main.db(env.projectId, env.tieringDb);
    await ensureCollections(tierDb, [tieringRecordsDef]);
    const col = tierDb.collection(tieringRecordsDef);
    const memo = "repeating cold tiering zstd compressible segment ".repeat(12);
    const seededIds: string[] = [];
    for (let offset = 0; offset < s.tieringDocs; offset += 200) {
      const batch = Array.from({ length: Math.min(200, s.tieringDocs - offset) }, (_, k) => ({ seq: offset + k, memo: `${memo}${offset + k}` }));
      for (const item of must(await col.bulkInsert(batch), `seed tiering ${offset}`).items) {
        seededIds.push(item.id);
      }
    }
    const probeId = seededIds[0] ?? "";
    const evictSamples: number[] = [];
    const hydrateSamples: number[] = [];

    await runOne("tiering", "tiering_evict", async () => {
      let conflictRetries = 0;
      let totalRaw = 0;
      const ratios: number[] = [];
      for (let r = 0; r < s.tieringRuns; r++) {
        let evicted: EvictDatabaseResponse | null = null;
        const t0 = now();
        for (let attempt = 0; attempt < 20 && evicted === null; attempt++) {
          const res = await tierDb.evict();
          if (res.ok) {
            evicted = res.data;
          } else if (res.error.code === "eviction_conflict") {
            conflictRetries++;
            await sleep(40);
          } else {
            throw new Error(`evict ${r}: ${res.error.code} (${res.error.status ?? "n/a"}): ${res.error.message}`);
          }
        }
        if (evicted === null) {
          throw new Error(`evict ${r} exhausted eviction_conflict retries`);
        }
        evictSamples.push(now() - t0);
        check(evicted.tier === "cold", `expected cold tier, got ${evicted.tier}`);
        check(evicted.compressedBytes < evicted.rawBytes, "zstd must compress below rawBytes");
        totalRaw += evicted.rawBytes;
        ratios.push(evicted.rawBytes / Math.max(evicted.compressedBytes, 1));
        const doc = must(await col.get(probeId), `cold point read ${r}`);
        check(doc.id === probeId, `cold doc mismatch ${doc.id}`);
        const coldStatus = must(await tierDb.getStorage(), `storage after cold read ${r}`);
        check(coldStatus.tier === "cold", `expected cold after point read, got ${coldStatus.tier}`);
        check(coldStatus.localBytes === 0, `expected 0 localBytes after cold point read, got ${coldStatus.localBytes}`);
        const { value: hydrated, ms } = await timed(async () => must(await tierDb.hydrate(), `cold hydrate ${r}`));
        hydrateSamples.push(ms);
        check(hydrated.tier === "hot" && hydrated.hydrated, `expected hot hydrated response, got tier=${hydrated.tier} hydrated=${hydrated.hydrated}`);
        const status = must(await tierDb.getStorage(), `storage after hydrate ${r}`);
        check(status.tier === "hot", `expected hot after hydrate, got ${status.tier}`);
      }
      return seqRow("tiering", "tiering_evict", evictSamples, s.tieringRuns, "evicts", {
        docs: s.tieringDocs,
        compressionRatio: round(mean(ratios), 2),
        conflictRetries,
      }, totalRaw);
    });

    await runOne("tiering", "tiering_cold_hydrate", async () => {
      check(hydrateSamples.length === s.tieringRuns, `only ${hydrateSamples.length}/${s.tieringRuns} hydrate samples were recorded`);
      return seqRow("tiering", "tiering_cold_hydrate", hydrateSamples, hydrateSamples.length, "hydrates", { docs: s.tieringDocs });
    });
  }

  if (selection.files) {
    const files = clients.main.files(env.projectId);
    const bucket = `bench_${env.sdk.replace(/[^a-z0-9]/g, "_")}_${tag}`;
    const createdBucket = await files.createBucket(bucket);
    if (!createdBucket.ok && createdBucket.error.code !== "bucket_exists") {
      throw new Error(`createBucket ${bucket}: ${createdBucket.error.message}`);
    }
    const smallPayload = new Uint8Array(randomBytes(s.filesSmallBytes));
    const largePayload = new Uint8Array(randomBytes(s.filesLargeBytes));
    const smallHash = sha256Hex(smallPayload);
    const largeHash = sha256Hex(largePayload);
    const smallKeys: string[] = [];
    const largeKeys: string[] = [];
    const octet = { contentType: "application/octet-stream" } as const;

    await runOne("files", "files_upload_small", async () => {
      await warm(2, async (k) => must(await files.putObject(bucket, `warm/obj-${k}.bin`, smallPayload, octet), `warm upload ${k}`));
      const samples: number[] = [];
      for (let i = 0; i < s.filesSmallCount; i++) {
        const key = `small/obj-${i}.bin`;
        const { value: info, ms } = await timed(async () => must(await files.putObject(bucket, key, smallPayload, octet), `upload small ${i}`));
        samples.push(ms);
        check(info.sizeBytes === s.filesSmallBytes, `small upload size ${info.sizeBytes}`);
        smallKeys.push(key);
      }
      return seqRow("files", "files_upload_small", samples, s.filesSmallCount, "uploads", { bytesEach: s.filesSmallBytes }, s.filesSmallCount * s.filesSmallBytes);
    });

    await runOne("files", "files_download_small", async () => {
      check(smallKeys.length > 0, "no small objects uploaded");
      const samples: number[] = [];
      let totalBytes = 0;
      for (const key of smallKeys) {
        const t0 = now();
        const dl = must(await files.getObject(bucket, key), `download ${key}`);
        const read = await dl.bytes();
        samples.push(now() - t0);
        await dl.close();
        const bytes = must(read, `read ${key}`);
        check(bytes.byteLength === s.filesSmallBytes && sha256Hex(bytes) === smallHash, `small download integrity ${key}`);
        totalBytes += bytes.byteLength;
      }
      return seqRow("files", "files_download_small", samples, smallKeys.length, "downloads", { bytesEach: s.filesSmallBytes }, totalBytes);
    });

    await runOne("files", "files_upload_large", async () => {
      const samples: number[] = [];
      for (let i = 0; i < s.filesLargeCount; i++) {
        const key = `large/blob-${i}.bin`;
        const { value: info, ms } = await timed(async () => must(await files.putObject(bucket, key, largePayload, octet), `upload large ${i}`));
        samples.push(ms);
        check(info.sizeBytes === s.filesLargeBytes, `large upload size ${info.sizeBytes}`);
        largeKeys.push(key);
      }
      return seqRow("files", "files_upload_large", samples, s.filesLargeCount, "uploads", { bytesEach: s.filesLargeBytes }, s.filesLargeCount * s.filesLargeBytes);
    });

    await runOne("files", "files_download_stream", async () => {
      check(largeKeys.length > 0, "no large objects uploaded");
      const samples: number[] = [];
      let totalBytes = 0;
      let totalChunks = 0;
      for (const key of largeKeys) {
        const chunks: Uint8Array[] = [];
        const t0 = now();
        const dl = must(await files.getObject(bucket, key), `download ${key}`);
        const body = dl.body;
        check(body !== null, `download ${key} has no body stream`);
        if (body !== null) {
          const reader = body.getReader();
          for (;;) {
            const next = await reader.read();
            if (next.done) {
              break;
            }
            chunks.push(next.value);
          }
        }
        samples.push(now() - t0);
        await dl.close();
        const bytes = Buffer.concat(chunks);
        check(bytes.byteLength === s.filesLargeBytes && sha256Hex(bytes) === largeHash, `download integrity ${key}`);
        totalBytes += bytes.byteLength;
        totalChunks += chunks.length;
      }
      return seqRow("files", "files_download_stream", samples, largeKeys.length, "downloads", {
        bytesEach: s.filesLargeBytes,
        chunksPerDownload: round(totalChunks / largeKeys.length, 1),
      }, totalBytes);
    });

    await runOne("files", "files_conditional_304", async () => {
      const key = smallKeys[0];
      check(key !== undefined, "no small object to revalidate");
      const first = must(await files.getObject(bucket, key ?? ""), "initial get for etag");
      await first.close();
      const etag = first.etag;
      check(etag !== null && etag.length > 0, "object has no etag");
      const conditional = async (label: string): Promise<number> => {
        const t0 = now();
        const dl = must(await files.getObject(bucket, key ?? "", { ifNoneMatch: etag ?? "" }), label);
        const ms = now() - t0;
        await dl.close();
        check(dl.notModified && dl.status === 304, `${label}: expected 304, got ${dl.status}`);
        return ms;
      };
      await warm(2, (k) => conditional(`warm conditional ${k}`));
      const samples: number[] = [];
      for (let i = 0; i < s.filesSmallCount; i++) {
        samples.push(await conditional(`conditional get ${i}`));
      }
      return seqRow("files", "files_conditional_304", samples, s.filesSmallCount, "revalidations");
    });

    await runOne("files", "files_range_download", async () => {
      const key = smallKeys[0];
      const start = 1024;
      const end = 5119;
      check(key !== undefined && s.filesSmallBytes > end, `range download needs a small object larger than ${end + 1} bytes`);
      const expected = smallPayload.subarray(start, end + 1);
      const samples: number[] = [];
      for (let i = 0; i < s.filesSmallCount; i++) {
        const t0 = now();
        const dl = must(await files.getObject(bucket, key ?? "", { range: { start, end } }), `range get ${i}`);
        const read = await dl.bytes();
        samples.push(now() - t0);
        await dl.close();
        const bytes = must(read, `range read ${i}`);
        check(dl.partial && dl.status === 206, `range get ${i}: expected 206, got ${dl.status}`);
        check(bytes.byteLength === expected.byteLength && Buffer.from(bytes).equals(Buffer.from(expected)), `range get ${i} returned wrong bytes`);
      }
      return seqRow("files", "files_range_download", samples, s.filesSmallCount, "ranges", { rangeBytes: expected.byteLength }, s.filesSmallCount * expected.byteLength);
    });

    await runOne("files", "files_parallel_upload", async () => {
      const shares = splitEvenly(s.filesParallelUploads, s.filesParallelWorkers);
      const samples: number[] = [];
      let uploaded = 0;
      const started = now();
      await Promise.all(
        shares.map(async (share, worker) => {
          for (let j = 0; j < share; j++) {
            const t0 = now();
            const info = must(await files.putObject(bucket, `parallel/w${worker}-${j}.bin`, smallPayload, octet), `parallel upload ${worker}/${j}`);
            samples.push(now() - t0);
            check(info.sizeBytes === s.filesSmallBytes, `parallel upload size ${info.sizeBytes}`);
            uploaded++;
          }
        }),
      );
      const wallMs = now() - started;
      check(uploaded === s.filesParallelUploads, `parallel uploaded ${uploaded}, expected ${s.filesParallelUploads}`);
      return wallRow("files", "files_parallel_upload", samples, wallMs, uploaded, "uploads", { workers: shares.length }, uploaded * s.filesSmallBytes);
    });
  }

  return rows;
}
