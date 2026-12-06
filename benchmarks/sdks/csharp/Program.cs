using TerraScale.Sdk;
using TerraScaleBench;

var mode = args.Length > 0 ? args[0] : "bench";
var env = BenchEnv.Read();
var startedAt = TimeProvider.System.GetUtcNow();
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
