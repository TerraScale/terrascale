using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScaleFeatureBench;

public sealed class BenchFailure(string message) : Exception(message);

public sealed record FeatureBenchRow(
    string Feature,
    string Name,
    string Status,
    long Ops,
    double TotalMs,
    double OpsPerSec,
    string Unit,
    double? MinMs,
    double? MeanMs,
    double? MaxMs,
    double? StddevMs,
    double? P50Ms,
    double? P95Ms,
    double? P99Ms,
    double? MbPerSec,
    Dictionary<string, JsonNode?> Extra,
    string? Error = null);

public sealed class BenchEnv
{
    public required string Url { get; init; }
    public required string PeerUrl { get; init; }
    public required string EdgeUrl { get; init; }
    public required string AtlasUrl { get; init; }
    public required string ApiKey { get; init; }
    public required string UserToken { get; init; }
    public required string Email { get; init; }
    public required string Password { get; init; }
    public required string ProjectId { get; init; }
    public required string MainDb { get; init; }
    public required string BackupDb { get; init; }
    public required string TieringDb { get; init; }
    public required string ReplDb { get; init; }
    public required string Sdk { get; init; }
    public required string RunTag { get; init; }
    public required int Categories { get; init; }
    public required JsonElement Workload { get; init; }
    public required HashSet<string>? Features { get; init; }

    public int W(string section, string key) =>
        Workload.TryGetProperty(section, out var sec) && sec.TryGetProperty(key, out var value)
            ? value.GetInt32()
            : throw new BenchFailure($"workload.json is missing {section}.{key}");

    public bool Wants(string feature) =>
        Features is null || Features.Contains(feature) || (feature == "atlas_edge" && Features.Contains("atlas"));

    public string Slug => Sdk.Replace('-', '_').Replace('.', '_').ToLowerInvariant();

    public static BenchEnv Load()
    {
        var path = Required("TS_FEAT_WORKLOAD");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement.Clone();
        var rawFilter = (Environment.GetEnvironmentVariable("TS_FEAT_FILTER") ?? string.Empty).Trim();
        var features = rawFilter.Length == 0
            ? null
            : rawFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
        return new BenchEnv
        {
            Url = Required("TS_URL"),
            PeerUrl = Required("TS_PEER_URL"),
            EdgeUrl = Required("TS_EDGE_URL"),
            AtlasUrl = Required("TS_ATLAS_URL"),
            ApiKey = Required("TS_KEY"),
            UserToken = Required("TS_USER_TOKEN"),
            Email = Required("TS_EMAIL"),
            Password = Required("TS_PASSWORD"),
            ProjectId = Required("TS_PROJECT"),
            MainDb = Required("TS_DB_MAIN"),
            BackupDb = Required("TS_DB_BACKUP"),
            TieringDb = Required("TS_DB_TIERING"),
            ReplDb = Required("TS_DB_REPL"),
            Sdk = Environment.GetEnvironmentVariable("TS_BENCH_SDK") is { Length: > 0 } s ? s : "csharp",
            RunTag = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            Categories = root.GetProperty("categories").GetInt32(),
            Workload = root,
            Features = features,
        };
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException($"missing environment variable {name}");
}

public static class Stats
{
    public static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    public static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;

    public static double Round(double value, int places = 3) => Math.Round(value, places, MidpointRounding.AwayFromZero);

    public static FeatureBenchRow Latency(
        string feature,
        string name,
        IEnumerable<double> samples,
        double totalMs,
        long ops,
        string unit,
        Dictionary<string, JsonNode?>? extra = null,
        long? bytes = null)
    {
        Ok.Check(ops > 0, $"{name} recorded no operations");
        var sorted = samples.OrderBy(static x => x).ToArray();
        var n = sorted.Length;
        var seconds = Math.Max(totalMs / 1000.0, 1e-6);
        double? mbPerSec = bytes is { } b ? Round(b / 1048576.0 / seconds, 2) : null;
        double? min = null;
        double? mean = null;
        double? max = null;
        double? stddev = null;
        if (n > 0)
        {
            var avg = sorted.Average();
            var variance = n > 1 ? sorted.Sum(x => (x - avg) * (x - avg)) / (n - 1) : 0;
            min = Round(sorted[0]);
            mean = Round(avg);
            max = Round(sorted[^1]);
            stddev = Round(Math.Sqrt(variance));
        }
        return new FeatureBenchRow(
            feature,
            name,
            "ok",
            ops,
            Round(totalMs, 2),
            Round(ops / seconds, 1),
            unit,
            min,
            mean,
            max,
            stddev,
            n > 0 ? Round(Percentile(sorted, 50)) : null,
            n >= 20 ? Round(Percentile(sorted, 95)) : null,
            n >= 100 ? Round(Percentile(sorted, 99)) : null,
            mbPerSec,
            extra ?? []);
    }

    public static double P50(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0)
        {
            return 0;
        }
        var sorted = samples.OrderBy(static x => x).ToArray();
        return Round(Percentile(sorted, 50));
    }

    public static double Mean(IReadOnlyList<double> samples) => samples.Count == 0 ? 0 : Round(samples.Average());

    public static FeatureBenchRow Failed(string feature, string name, Exception ex) =>
        new(feature, name, "failed", 0, 0, 0, "ops", null, null, null, null, null, null, null, null, [], $"{ex.GetType().Name}: {ex.Message}");

    private static double Percentile(double[] sorted, double p)
    {
        var idx = Math.Clamp((int)Math.Ceiling(p / 100.0 * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }
}

public sealed class BenchRunner(BenchEnv env)
{
    public const int WarmupRuns = 3;

    private readonly List<FeatureBenchRow> _rows = [];

    public static async Task WarmAsync(int runs, Func<int, Task> fn)
    {
        for (var k = 0; k < runs; k++)
        {
            await fn(k);
        }
    }

    public IReadOnlyList<FeatureBenchRow> Rows => _rows;

    public bool Wants(string feature) => env.Wants(feature);

    public async Task RunSafeAsync(string feature, string name, Func<Task<FeatureBenchRow>> fn)
    {
        if (!env.Wants(feature))
        {
            return;
        }
        FeatureBenchRow row;
        try
        {
            row = await fn();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            row = Stats.Failed(feature, name, ex);
        }
        Emitter.Row(row);
        _rows.Add(row);
    }

    public void RecordFailure(string feature, string name, Exception ex)
    {
        var row = Stats.Failed(feature, name, ex);
        Emitter.Row(row);
        _rows.Add(row);
    }

    public async Task<bool> SetupAsync(string feature, string name, Func<Task> fn)
    {
        try
        {
            await fn();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordFailure(feature, name, ex);
            return false;
        }
    }
}

public static class Emitter
{
    public static void Log(string line) => Console.WriteLine(line);

    public static void Row(FeatureBenchRow row)
    {
        if (row.Status != "ok")
        {
            Log($"  {row.Feature,-12} {row.Name,-26} FAILED {row.Error}");
            return;
        }
        var extra = row.MbPerSec is { } mb ? $"  {mb.ToString("0.00", CultureInfo.InvariantCulture)}MB/s" : string.Empty;
        Log($"  {row.Feature,-12} {row.Name,-26} {row.OpsPerSec,9:0.0} {row.Unit}/s  p50 {Fmt(row.P50Ms)}ms  p95 {Fmt(row.P95Ms)}ms{extra}");
    }

    public static void Report(string sdk, DateTimeOffset startedAt, IReadOnlyList<FeatureBenchRow> rows)
    {
        var root = new JsonObject
        {
            ["sdk"] = sdk,
            ["runtime"] = new JsonObject
            {
                ["name"] = "dotnet",
                ["version"] = Environment.Version.ToString(),
                ["platform"] = OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "darwin" : "win32",
                ["arch"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            },
            ["startedAt"] = startedAt.ToString("O"),
            ["finishedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["benchmarks"] = new JsonArray([.. rows.Select(SerializeRow)]),
        };
        Console.WriteLine($"@@RESULT {root.ToJsonString()}");
    }

    private static string Fmt(double? value) => value is { } v ? v.ToString("0.###", CultureInfo.InvariantCulture) : "-";

    private static JsonNode SerializeRow(FeatureBenchRow row)
    {
        var extra = new JsonObject();
        foreach (var kv in row.Extra)
        {
            extra[kv.Key] = kv.Value?.DeepClone();
        }
        var obj = new JsonObject
        {
            ["feature"] = row.Feature,
            ["name"] = row.Name,
            ["status"] = row.Status,
            ["ops"] = row.Ops,
            ["totalMs"] = row.TotalMs,
            ["opsPerSec"] = row.OpsPerSec,
            ["unit"] = row.Unit,
            ["minMs"] = row.MinMs,
            ["meanMs"] = row.MeanMs,
            ["maxMs"] = row.MaxMs,
            ["stddevMs"] = row.StddevMs,
            ["p50Ms"] = row.P50Ms,
            ["p95Ms"] = row.P95Ms,
            ["p99Ms"] = row.P99Ms,
            ["mbPerSec"] = row.MbPerSec,
            ["extra"] = extra,
        };
        if (row.Error is not null)
        {
            obj["error"] = row.Error;
        }
        return obj;
    }
}

public static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe, int pollMs = 5, Action? tick = null)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            tick?.Invoke();
            if (condition())
            {
                return;
            }
            if (Stopwatch.GetElapsedTime(start) > timeout)
            {
                throw new TimeoutException(describe());
            }
            await Task.Delay(pollMs);
        }
    }
}
