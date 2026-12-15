using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class StorageBench(BenchEnv env, BenchRunner runner, TerraScaleClient client)
{
    private const long MarkerSeqBase = 900_000;
    private const long PostSeqBase = 950_000;

    public async Task RunAsync()
    {
        if (runner.Wants("backups"))
        {
            await RunBackupsAsync();
        }
        if (runner.Wants("tiering"))
        {
            await RunTieringAsync();
        }
        if (runner.Wants("files"))
        {
            await RunFilesAsync();
        }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private async Task RunBackupsAsync()
    {
        var backupDb = client.Database(env.ProjectId, env.BackupDb);
        var col = backupDb.Collection<BackupRecord>();
        var totalDocs = env.W("storage", "backupDocs");
        var runs = env.W("storage", "backupRuns");
        var ready = await runner.SetupAsync("backups", "backup_setup", async () =>
        {
            Ok.CollectionOrExists(await col.CreateCollectionAsync(Fixtures.BackupRecordsSchema()), "create backup_records");
            var memo = string.Concat(Enumerable.Repeat("terrascale-backup-payload-segment-", 8));
            for (var offset = 0; offset < totalDocs; offset += 200)
            {
                var batchSize = Math.Min(200, totalDocs - offset);
                var docs = new BackupRecord[batchSize];
                for (var k = 0; k < batchSize; k++)
                {
                    docs[k] = new BackupRecord(offset + k, $"b-{(offset + k) % 8}", $"{memo}{offset + k}");
                }
                Ok.BulkInsertTyped(await col.BulkInsertAsync(docs), $"seed backup {offset}");
            }
        });
        if (!ready)
        {
            return;
        }
        var backups = new List<BackupInfo>(runs);
        var markerIds = new List<string>(runs);

        await runner.RunSafeAsync("backups", "backup_create", async () =>
        {
            var samples = new List<double>(runs);
            long totalRaw = 0;
            long totalCompressed = 0;
            double ratioSum = 0;
            double timedMs = 0;
            for (var r = 0; r < runs; r++)
            {
                var marker = Ok.Doc(
                    await col.InsertAsync(new BackupRecord(MarkerSeqBase + r, "marker", $"marker-{env.RunTag}-{r}")),
                    $"insert backup marker {r}");
                markerIds.Add(marker.Id);
                var t0 = Stopwatch.GetTimestamp();
                var info = Ok.Backup(await backupDb.CreateBackupAsync($"bench-{env.Slug}-{env.RunTag}-{r}"), $"createBackup {r}");
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                Ok.Check(info.Status == BackupStatuses.Completed, $"backup status {info.Status}");
                Ok.Check(info.CompressedBytes > 0, $"backup {r} has no compressed bytes");
                backups.Add(info);
                totalRaw += info.RawBytes;
                totalCompressed += info.CompressedBytes;
                ratioSum += (double)info.RawBytes / info.CompressedBytes;
            }
            var listed = Ok.Backups(await backupDb.GetBackupListAsync(), "listBackups");
            Ok.Check(backups.All(b => listed.Any(l => l.Id == b.Id)), $"listBackups missing created backups ({listed.Count} listed)");
            return Stats.Latency(
                "backups",
                "backup_create",
                samples,
                timedMs,
                runs,
                "backups",
                new Dictionary<string, JsonNode?>
                {
                    ["docs"] = totalDocs,
                    ["rawBytes"] = totalRaw,
                    ["compressedBytes"] = totalCompressed,
                    ["avgCompressionRatio"] = Stats.Round(ratioSum / runs, 2),
                },
                totalCompressed);
        });

        await runner.RunSafeAsync("backups", "backup_download", async () =>
        {
            Ok.Check(backups.Count > 0, "backup_download needs backups from backup_create");
            var samples = new List<double>(backups.Count);
            long totalBytes = 0;
            double timedMs = 0;
            foreach (var info in backups)
            {
                var t0 = Stopwatch.GetTimestamp();
                await using var dl = Ok.BackupDownload(await backupDb.DownloadBackupAsync(info.Id), $"downloadBackup {info.Id}");
                var bytes = await dl.ReadAllBytesAsync();
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                var hash = Sha(bytes);
                Ok.Check(bytes.Length == info.CompressedBytes, $"backup {info.Id} size {bytes.Length} != {info.CompressedBytes}");
                Ok.Check(dl.Sha256 is null || string.Equals(dl.Sha256, hash, StringComparison.OrdinalIgnoreCase), $"backup {info.Id} header sha mismatch");
                Ok.Check(info.CompressedSha256 is null || string.Equals(info.CompressedSha256, hash, StringComparison.OrdinalIgnoreCase), $"backup {info.Id} compressedSha256 mismatch");
                Ok.Check(dl.Sha256 is not null || info.CompressedSha256 is not null, $"backup {info.Id} exposes no sha256 to verify");
                totalBytes += bytes.Length;
            }
            return Stats.Latency(
                "backups",
                "backup_download",
                samples,
                timedMs,
                backups.Count,
                "downloads",
                new Dictionary<string, JsonNode?> { ["bytes"] = totalBytes, ["verified"] = backups.Count },
                totalBytes);
        });

        await runner.RunSafeAsync("backups", "backup_restore", async () =>
        {
            Ok.Check(backups.Count > 0, "backup_restore needs backups from backup_create");
            var samples = new List<double>(backups.Count);
            long lastEpoch = 0;
            double timedMs = 0;
            for (var r = 0; r < backups.Count; r++)
            {
                var post = Ok.Doc(
                    await col.InsertAsync(new BackupRecord(PostSeqBase + r, "post", $"post-{env.RunTag}-{r}")),
                    $"post-backup write {r}");
                var t0 = Stopwatch.GetTimestamp();
                var restored = Ok.BackupRestore(await backupDb.RestoreBackupAsync(backups[r].Id), $"restoreBackup {backups[r].Id}");
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                Ok.Check(restored.RestoreEpoch > lastEpoch, $"restoreEpoch did not advance ({restored.RestoreEpoch})");
                lastEpoch = restored.RestoreEpoch;
                for (var m = 0; m < markerIds.Count; m++)
                {
                    var found = Ok.DocOrMissing(await col.GetAsync(markerIds[m]), $"marker {m} after restore {r}");
                    Ok.Check((found is not null) == (m <= r), $"restore {r}: marker {m} present={found is not null}");
                    Ok.Check(found is null || found.Data.Seq == MarkerSeqBase + m, $"restore {r}: marker {m} payload mismatch");
                }
                Ok.Check(Ok.DocOrMissing(await col.GetAsync(post.Id), $"post doc after restore {r}") is null, $"restore {r} kept post-backup doc");
                var countAfter = Ok.Count(await col.CountAsync(), $"count after restore {r}");
                Ok.Check(countAfter == totalDocs + r + 1, $"restore {r} expected {totalDocs + r + 1} docs, got {countAfter}");
            }
            return Stats.Latency(
                "backups",
                "backup_restore",
                samples,
                timedMs,
                backups.Count,
                "restores",
                new Dictionary<string, JsonNode?> { ["docs"] = totalDocs, ["restoreEpoch"] = lastEpoch });
        });

        await runner.RunSafeAsync("backups", "backup_restore_live_rewind", () => LiveRewindAsync(backupDb, col, backups));
    }

    private async Task<FeatureBenchRow> LiveRewindAsync(DatabaseClient backupDb, CollectionClient<BackupRecord> col, List<BackupInfo> backups)
    {
        Ok.Check(backups.Count > 0, "backup_restore_live_rewind needs backups from backup_create");
        var runs = backups.Count;
        var timeout = TimeSpan.FromMilliseconds(env.W("realtime", "timeoutMs"));
        var bucket = $"rewind_{env.RunTag}";
        var target = backups[^1];
        var samples = new List<double>(runs);
        var restoreSamples = new List<double>(runs);
        await using var live = backupDb.Live();
        using var feed = live.Query<BackupRecord>("backup_records", q => q.WhereEq("bucket", bucket).Limit(100));
        await Wait.UntilAsync(() => feed.Current.Status == LiveStatus.Live, timeout, () => $"rewind live not ready ({feed.Current.Status})");
        var started = Stopwatch.GetTimestamp();
        for (var r = 0; r < runs; r++)
        {
            var post = Ok.Doc(await col.InsertAsync(new BackupRecord(PostSeqBase + 100 + r, bucket, $"rewind-{r}")), $"rewind post write {r}");
            await Wait.UntilAsync(() => feed.Current.ById.ContainsKey(post.Id), timeout, () => $"rewind {r}: post-backup doc never appeared live");
            var t0 = Stopwatch.GetTimestamp();
            Ok.BackupRestore(await backupDb.RestoreBackupAsync(target.Id), $"rewind restore {r}");
            restoreSamples.Add(Stats.Ms(t0));
            await Wait.UntilAsync(
                () => !feed.Current.ById.ContainsKey(post.Id),
                timeout,
                () => $"rewind {r}: live handle still shows post-backup doc ({feed.Current.Status})",
                2);
            samples.Add(Stats.Ms(t0));
        }
        return Stats.Latency(
            "backups",
            "backup_restore_live_rewind",
            samples,
            Stats.Ms(started),
            runs,
            "rewinds",
            new Dictionary<string, JsonNode?> { ["restoreP50Ms"] = Stats.P50(restoreSamples), ["backupId"] = target.Id });
    }

    private async Task RunTieringAsync()
    {
        var tierDb = client.Database(env.ProjectId, env.TieringDb);
        var col = tierDb.Collection<TieringRecord>();
        var totalDocs = env.W("storage", "tieringDocs");
        string? probeId = null;
        var ready = await runner.SetupAsync("tiering", "tiering_setup", async () =>
        {
            Ok.CollectionOrExists(await col.CreateCollectionAsync(Fixtures.TieringRecordsSchema()), "create tiering_records");
            var memo = string.Concat(Enumerable.Repeat("repeating cold tiering zstd compressible segment ", 12));
            for (var offset = 0; offset < totalDocs; offset += 200)
            {
                var batchSize = Math.Min(200, totalDocs - offset);
                var docs = new TieringRecord[batchSize];
                for (var k = 0; k < batchSize; k++)
                {
                    docs[k] = new TieringRecord(offset + k, $"{memo}{offset + k}");
                }
                var inserted = Ok.BulkInsertTyped(await col.BulkInsertAsync(docs), $"seed tiering {offset}");
                probeId ??= inserted.Items[0].Id;
            }
        });
        if (!ready || probeId is null)
        {
            return;
        }
        var runs = env.W("storage", "tieringRuns");
        var hydrateSamples = new List<double>(runs);

        await runner.RunSafeAsync("tiering", "tiering_evict", async () =>
        {
            var evictSamples = new List<double>(runs);
            var conflictRetries = 0;
            double lastRatio = 0;
            long totalRaw = 0;
            for (var r = 0; r < runs; r++)
            {
                EvictDatabaseResponse? evicted = null;
                var t0 = Stopwatch.GetTimestamp();
                for (var attempt = 0; attempt < 20 && evicted is null; attempt++)
                {
                    evicted = Ok.EvictOrConflict(await tierDb.EvictAsync(), $"evict {r}");
                    if (evicted is null)
                    {
                        conflictRetries++;
                        await Task.Delay(40);
                    }
                }
                evictSamples.Add(Stats.Ms(t0));
                Ok.Check(evicted is not null, $"evict {r} exhausted conflict retries");
                Ok.Check(evicted!.Tier == StorageTiers.Cold, $"expected cold tier, got {evicted.Tier}");
                Ok.Check(evicted.CompressedBytes < evicted.RawBytes, "zstd must compress below rawBytes");
                totalRaw += evicted.RawBytes;
                lastRatio = Stats.Round((double)evicted.RawBytes / Math.Max(evicted.CompressedBytes, 1), 2);

                var doc = Ok.Doc(await col.GetAsync(probeId), $"cold point read {r}");
                Ok.Check(doc.Id == probeId, $"cold doc mismatch {doc.Id}");
                var coldStatus = Ok.Storage(await tierDb.GetStorageAsync(), $"storage after cold read {r}");
                Ok.Check(coldStatus.Tier == StorageTiers.Cold, $"expected cold after point read, got {coldStatus.Tier}");
                Ok.Check(coldStatus.LocalBytes == 0, $"expected 0 localBytes after cold point read, got {coldStatus.LocalBytes}");

                var th0 = Stopwatch.GetTimestamp();
                var hydrated = Ok.Hydrate(await tierDb.HydrateAsync(), $"cold hydrate {r}");
                hydrateSamples.Add(Stats.Ms(th0));
                Ok.Check(hydrated.Tier == StorageTiers.Hot && hydrated.Hydrated, $"expected hot hydrated response, got tier={hydrated.Tier} hydrated={hydrated.Hydrated}");
                var status = Ok.Storage(await tierDb.GetStorageAsync(), $"storage after hydrate {r}");
                Ok.Check(status.Tier == StorageTiers.Hot, $"expected hot after hydrate, got {status.Tier}");
            }
            return Stats.Latency(
                "tiering",
                "tiering_evict",
                evictSamples,
                evictSamples.Sum(),
                runs,
                "evicts",
                new Dictionary<string, JsonNode?>
                {
                    ["docs"] = totalDocs,
                    ["compressionRatio"] = lastRatio,
                    ["conflictRetries"] = conflictRetries,
                },
                totalRaw);
        });

        await runner.RunSafeAsync("tiering", "tiering_cold_hydrate", () =>
        {
            Ok.Check(hydrateSamples.Count == runs, $"tiering_cold_hydrate has {hydrateSamples.Count}/{runs} samples");
            return Task.FromResult(Stats.Latency(
                "tiering",
                "tiering_cold_hydrate",
                hydrateSamples,
                hydrateSamples.Sum(),
                hydrateSamples.Count,
                "hydrates",
                new Dictionary<string, JsonNode?> { ["docs"] = totalDocs }));
        });
    }
}
