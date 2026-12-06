using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScaleBench;

public sealed record BenchResult(
    string Name,
    string Kind,
    string Status,
    long Ops,
    double TotalMs,
    double OpsPerSec,
    string Unit,
    double? P50Ms,
    double? P95Ms,
    double? P99Ms,
    double? MbPerSec,
    IReadOnlyDictionary<string, object> Extra,
    string? Error = null);

public sealed record E2eStep(string Name, bool Ok, double Ms, string? Detail);

public sealed record BenchEnv(
    string Url,
    string ApiKey,
    string ProjectId,
    string Database,
    string Collection,
    string Fixtures,
    JsonObject Workload,
    string Sdk,
    IReadOnlySet<string>? Only)
{
    public static BenchEnv Read()
    {
        var only = Environment.GetEnvironmentVariable("TS_BENCH_ONLY");
        var workload = JsonNode.Parse(File.ReadAllText(Required("TS_BENCH_WORKLOAD")))?.AsObject()
            ?? throw new InvalidOperationException("workload.json is empty");
        return new BenchEnv(
            Required("TS_URL"),
            Required("TS_KEY"),
            Required("TS_PROJECT"),
            Required("TS_DB"),
            Required("TS_COLLECTION"),
            Required("TS_BENCH_FIXTURES"),
            workload,
            Environment.GetEnvironmentVariable("TS_BENCH_SDK") ?? "csharp",
            string.IsNullOrWhiteSpace(only) ? null : only.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal));
    }

    public int Real(string bench, string key) => Workload["real"]![bench]![key]!.GetValue<int>();

    public int Micro(string bench, string key) => Workload["micro"]![bench]![key]!.GetValue<int>();

    public int Categories => Workload["categories"]!.GetValue<int>();

    public bool Wants(string name) => Only is null || Only.Contains(name);

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"missing environment variable {name}");
}

public static class Stats
{
    public static double Ms(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    public static double Ms(long startTimestamp, long endTimestamp) => Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalMilliseconds;

    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }
        var rank = (int)Math.Ceiling(p / 100 * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    public static BenchResult Latency(
        string name,
        string kind,
        IEnumerable<double> samples,
        double totalMs,
        long ops,
        string unit,
        IReadOnlyDictionary<string, object>? extra = null,
        long? bytes = null)
    {
        var sorted = samples.Order().ToList();
        var has = sorted.Count > 0;
        return new BenchResult(
            name,
            kind,
            "ok",
            ops,
            Math.Round(totalMs, 3),
            Math.Round(ops / (totalMs / 1000), 1),
            unit,
            has ? Math.Round(Percentile(sorted, 50), 4) : null,
            has ? Math.Round(Percentile(sorted, 95), 4) : null,
            has ? Math.Round(Percentile(sorted, 99), 4) : null,
            bytes is { } b ? Math.Round(b / (1024.0 * 1024.0) / (totalMs / 1000), 2) : null,
            extra ?? new Dictionary<string, object>());
    }

    public static BenchResult Failed(string name, string kind, Exception error) =>
        new(name, kind, "failed", 0, 0, 0, "ops", null, null, null, null, new Dictionary<string, object>(), error.Message);
}

public static class Emitter
{
    public static void Log(string message) => Console.Error.WriteLine(message);

    public static void Emit(
        string sdk,
        string suite,
        DateTimeOffset startedAt,
        IReadOnlyList<BenchResult> benchmarks,
        IReadOnlyList<E2eStep>? steps)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("sdk", sdk);
            w.WriteString("suite", suite);
            w.WriteStartObject("runtime");
            w.WriteString("name", ".NET");
            w.WriteString("version", RuntimeInformation.FrameworkDescription.Replace(".NET ", string.Empty, StringComparison.Ordinal));
            w.WriteString("platform", RuntimeInformation.OSDescription);
            w.WriteString("arch", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
            w.WriteEndObject();
            w.WriteString("startedAt", startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteString("finishedAt", TimeProvider.System.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteStartArray("benchmarks");
            foreach (var b in benchmarks)
            {
                WriteBench(w, b);
            }
            w.WriteEndArray();
            if (steps is null)
            {
                w.WriteNull("e2e");
            }
            else
            {
                w.WriteStartObject("e2e");
                w.WriteNumber("passed", steps.Count(s => s.Ok));
                w.WriteNumber("failed", steps.Count(s => !s.Ok));
                w.WriteStartArray("steps");
                foreach (var s in steps)
                {
                    w.WriteStartObject();
                    w.WriteString("name", s.Name);
                    w.WriteBoolean("ok", s.Ok);
                    w.WriteNumber("ms", Math.Round(s.Ms, 2));
                    if (s.Detail is not null)
                    {
                        w.WriteString("detail", s.Detail);
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        Console.Out.Write("@@RESULT ");
        Console.Out.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
        Console.Out.Flush();
    }

    private static void WriteBench(Utf8JsonWriter w, BenchResult b)
    {
        w.WriteStartObject();
        w.WriteString("name", b.Name);
        w.WriteString("kind", b.Kind);
        w.WriteString("status", b.Status);
        w.WriteNumber("ops", b.Ops);
        w.WriteNumber("totalMs", b.TotalMs);
        w.WriteNumber("opsPerSec", b.OpsPerSec);
        w.WriteString("unit", b.Unit);
        WriteNullable(w, "p50Ms", b.P50Ms);
        WriteNullable(w, "p95Ms", b.P95Ms);
        WriteNullable(w, "p99Ms", b.P99Ms);
        WriteNullable(w, "mbPerSec", b.MbPerSec);
        w.WriteStartObject("extra");
        foreach (var (key, value) in b.Extra)
        {
            switch (value)
            {
                case string text:
                    w.WriteString(key, text);
                    break;
                case int number:
                    w.WriteNumber(key, number);
                    break;
                case long number:
                    w.WriteNumber(key, number);
                    break;
                case double number:
                    w.WriteNumber(key, number);
                    break;
                default:
                    w.WriteString(key, value.ToString());
                    break;
            }
        }
        w.WriteEndObject();
        if (b.Error is not null)
        {
            w.WriteString("error", b.Error);
        }
        w.WriteEndObject();
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
    }
}
