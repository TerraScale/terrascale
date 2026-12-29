using System.Text.Json.Nodes;
using TerraScale;
using TerraScaleBench;

var mode = args.Length > 0 ? args[0] : "bench";
var startedAt = TimeProvider.System.GetUtcNow();

if (mode == "queues")
{
    var url = Environment.GetEnvironmentVariable("TS_URL") ?? throw new InvalidOperationException("missing TS_URL");
    var key = Environment.GetEnvironmentVariable("TS_KEY") ?? throw new InvalidOperationException("missing TS_KEY");
    var project = Environment.GetEnvironmentVariable("TS_PROJECT") ?? throw new InvalidOperationException("missing TS_PROJECT");
    var database = Environment.GetEnvironmentVariable("TS_DB") ?? throw new InvalidOperationException("missing TS_DB");
    var sdk = Environment.GetEnvironmentVariable("TS_BENCH_SDK") ?? "csharp";
    var workloadPath = Environment.GetEnvironmentVariable("TS_BENCH_WORKLOAD") ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workload.json"));
    var workload = JsonNode.Parse(File.ReadAllText(workloadPath))?.AsObject() ?? throw new InvalidOperationException("workload.json is empty");
    var queueResults = await new QueueBench(url.TrimEnd('/'), key, project, database, workload, sdk).RunAsync();
    Emitter.Emit(sdk, "bench", startedAt, queueResults, null);
    return queueResults.Any(r => r.Status == "failed") ? 1 : 0;
}

var env = BenchEnv.Read();
using var client = new TerraScaleClient(new Uri(env.Url), env.ApiKey);
var db = client.Database(env.ProjectId, env.Database);

if (mode == "e2e")
{
    Emitter.Log($"[{env.Sdk}] .NET {Environment.Version} source-gen consumer E2E -> {env.Url}");
    var steps = await new E2eSuite(env, client).RunAsync();
    Emitter.Emit(env.Sdk, "e2e", startedAt, [], steps);
    return steps.All(s => s.Ok) ? 0 : 1;
}

Emitter.Log($"[{env.Sdk}] .NET {Environment.Version} -> {env.Url} collection {env.Collection}");
var results = new List<BenchResult>();
Emitter.Log($"[{env.Sdk}] real-server benchmarks");
results.AddRange(await new RealBench(env, db).RunAsync());
Emitter.Log($"[{env.Sdk}] micro benchmarks");
results.AddRange(await new MicroBench(env).RunAsync());
Emitter.Emit(env.Sdk, "bench", startedAt, results, null);
return results.Any(r => r.Status == "failed") ? 1 : 0;
