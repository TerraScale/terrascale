using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class StorageBench
{
    private const string OctetStream = "application/octet-stream";
    private const long RangeFrom = 1024;
    private const long RangeTo = 5119;

    private async Task RunFilesAsync()
    {
        var files = client.Files(env.ProjectId);
        var bucket = $"bench_{env.Slug}";
        var smallCount = env.W("storage", "filesSmallCount");
        var smallBytes = env.W("storage", "filesSmallBytes");
        var largeCount = env.W("storage", "filesLargeCount");
        var largeBytes = env.W("storage", "filesLargeBytes");
        var parallelWorkers = env.W("storage", "filesParallelWorkers");
        var parallelUploads = env.W("storage", "filesParallelUploads");
        var ready = await runner.SetupAsync("files", "files_setup", async () =>
            Ok.BucketOrExists(await files.CreateBucketAsync(bucket), $"createBucket {bucket}"));
        if (!ready)
        {
            return;
        }
        var smallPayload = RandomNumberGenerator.GetBytes(smallBytes);
        var smallHash = Sha(smallPayload);
        var largePayload = RandomNumberGenerator.GetBytes(largeBytes);
        var largeHash = Sha(largePayload);
        var smallKeys = new List<string>(smallCount);
        var largeKeys = new List<string>(largeCount);

        await runner.RunSafeAsync("files", "files_upload_small", async () =>
        {
            var samples = new List<double>(smallCount);
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < smallCount; i++)
            {
                var key = $"small/obj-{i}.bin";
                var t0 = Stopwatch.GetTimestamp();
                var info = Ok.Upload(await files.UploadAsync(bucket, key, smallPayload, OctetStream), $"upload small {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(info.SizeBytes == smallBytes, $"small upload size {info.SizeBytes}");
                Ok.Check(string.Equals(info.Sha256, smallHash, StringComparison.OrdinalIgnoreCase), $"small upload sha {key}");
                smallKeys.Add(key);
            }
            return Stats.Latency(
                "files",
                "files_upload_small",
                samples,
                Stats.Ms(started),
                smallCount,
                "uploads",
                new Dictionary<string, JsonNode?> { ["bytesEach"] = smallBytes },
                (long)smallCount * smallBytes);
        });

        await runner.RunSafeAsync("files", "files_download_small", async () =>
        {
            Ok.Check(smallKeys.Count > 0, "files_download_small needs objects from files_upload_small");
            var samples = new List<double>(smallKeys.Count);
            long totalBytes = 0;
            double timedMs = 0;
            foreach (var key in smallKeys)
            {
                var t0 = Stopwatch.GetTimestamp();
                await using var dl = Ok.Download(await files.DownloadAsync(bucket, key), $"download small {key}");
                var bytes = await dl.ReadAllBytesAsync();
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                Ok.Check(bytes.Length == smallBytes && Sha(bytes) == smallHash, $"small download integrity {key}");
                totalBytes += bytes.Length;
            }
            return Stats.Latency(
                "files",
                "files_download_small",
                samples,
                timedMs,
                smallKeys.Count,
                "downloads",
                new Dictionary<string, JsonNode?> { ["bytesEach"] = smallBytes },
                totalBytes);
        });

        await runner.RunSafeAsync("files", "files_upload_large", async () =>
        {
            var samples = new List<double>(largeCount);
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < largeCount; i++)
            {
                var key = $"large/blob-{i}.bin";
                var t0 = Stopwatch.GetTimestamp();
                var info = Ok.Upload(await files.UploadAsync(bucket, key, largePayload, OctetStream), $"upload large {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(info.SizeBytes == largeBytes, $"large upload size {info.SizeBytes}");
                largeKeys.Add(key);
            }
            return Stats.Latency(
                "files",
                "files_upload_large",
                samples,
                Stats.Ms(started),
                largeCount,
                "uploads",
                new Dictionary<string, JsonNode?> { ["bytesEach"] = largeBytes },
                (long)largeCount * largeBytes);
        });

        await runner.RunSafeAsync("files", "files_download_stream", async () =>
        {
            Ok.Check(largeKeys.Count > 0, "files_download_stream needs objects from files_upload_large");
            var samples = new List<double>(largeKeys.Count);
            long totalBytes = 0;
            double timedMs = 0;
            foreach (var key in largeKeys)
            {
                var t0 = Stopwatch.GetTimestamp();
                await using var dl = Ok.Download(await files.DownloadAsync(bucket, key), $"download {key}");
                var bytes = await dl.ReadAllBytesAsync();
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                var hash = Sha(bytes);
                Ok.Check(bytes.Length == largeBytes && hash == largeHash, $"download integrity {key}");
                Ok.Check(dl.Sha256 is null || string.Equals(dl.Sha256, hash, StringComparison.OrdinalIgnoreCase), $"download sha header {key}");
                totalBytes += bytes.Length;
            }
            return Stats.Latency(
                "files",
                "files_download_stream",
                samples,
                timedMs,
                largeKeys.Count,
                "downloads",
                new Dictionary<string, JsonNode?> { ["bytesEach"] = largeBytes },
                totalBytes);
        });

        await runner.RunSafeAsync("files", "files_conditional_304", async () =>
        {
            Ok.Check(smallKeys.Count > 0, "files_conditional_304 needs objects from files_upload_small");
            var samples = new List<double>(smallKeys.Count);
            double timedMs = 0;
            foreach (var key in smallKeys)
            {
                var head = Ok.Head(await files.HeadObjectAsync(bucket, key), $"head {key}");
                Ok.Check(head.ETag is { Length: > 0 }, $"head {key} returned no ETag");
                var t0 = Stopwatch.GetTimestamp();
                await using var dl = Ok.Download(
                    await files.DownloadAsync(bucket, key, new DownloadOptions { IfNoneMatch = head.ETag }),
                    $"conditional download {key}");
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                Ok.Check(dl.NotModified, $"conditional download {key} was not 304");
            }
            return Stats.Latency("files", "files_conditional_304", samples, timedMs, smallKeys.Count, "requests");
        });

        await runner.RunSafeAsync("files", "files_range_download", async () =>
        {
            Ok.Check(smallKeys.Count > 0, "files_range_download needs objects from files_upload_small");
            Ok.Check(smallBytes > RangeTo, $"filesSmallBytes {smallBytes} too small for range {RangeFrom}-{RangeTo}");
            var expected = smallPayload.AsSpan((int)RangeFrom, (int)(RangeTo - RangeFrom + 1)).ToArray();
            var samples = new List<double>(smallKeys.Count);
            long totalBytes = 0;
            double timedMs = 0;
            foreach (var key in smallKeys)
            {
                var t0 = Stopwatch.GetTimestamp();
                await using var dl = Ok.Download(
                    await files.DownloadAsync(bucket, key, new DownloadOptions { Range = DownloadOptions.ByteRange(RangeFrom, RangeTo) }),
                    $"range download {key}");
                var bytes = await dl.ReadAllBytesAsync();
                var ms = Stats.Ms(t0);
                samples.Add(ms);
                timedMs += ms;
                Ok.Check(dl.IsPartial, $"range download {key} was not 206");
                Ok.Check(bytes.AsSpan().SequenceEqual(expected), $"range download {key} bytes mismatch ({bytes.Length} bytes)");
                totalBytes += bytes.Length;
            }
            return Stats.Latency(
                "files",
                "files_range_download",
                samples,
                timedMs,
                smallKeys.Count,
                "downloads",
                new Dictionary<string, JsonNode?> { ["rangeBytes"] = expected.Length },
                totalBytes);
        });

        await runner.RunSafeAsync("files", "files_parallel_upload", async () =>
        {
            var samples = new ConcurrentBag<double>();
            var next = -1;
            var started = Stopwatch.GetTimestamp();
            var tasks = Enumerable.Range(0, parallelWorkers).Select(worker => Task.Run(async () =>
            {
                for (var i = Interlocked.Increment(ref next); i < parallelUploads; i = Interlocked.Increment(ref next))
                {
                    var key = $"parallel/{env.RunTag}/obj-{i}.bin";
                    var t0 = Stopwatch.GetTimestamp();
                    var info = Ok.Upload(await files.UploadAsync(bucket, key, smallPayload, OctetStream), $"parallel upload {i}");
                    samples.Add(Stats.Ms(t0));
                    Ok.Check(info.SizeBytes == smallBytes, $"parallel upload {i} size {info.SizeBytes}");
                }
            }));
            await Task.WhenAll(tasks);
            var wall = Stats.Ms(started);
            Ok.Check(samples.Count == parallelUploads, $"parallel uploads {samples.Count}/{parallelUploads}");
            return Stats.Latency(
                "files",
                "files_parallel_upload",
                samples,
                wall,
                parallelUploads,
                "uploads",
                new Dictionary<string, JsonNode?> { ["workers"] = parallelWorkers, ["bytesEach"] = smallBytes },
                (long)parallelUploads * smallBytes);
        });
    }
}
