using TerraScale.Sdk;
using TerraScaleFeatureBench;

var env = BenchEnv.Load();
var startedAt = DateTimeOffset.UtcNow;
Emitter.Log($"{env.Sdk} (dotnet {Environment.Version}) feature benchmarks");
var runner = new BenchRunner(env);

using var gru = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = new Uri(env.Url), Token = env.ApiKey, ForwardBookmarks = true });
using var fra = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = new Uri(env.PeerUrl), Token = env.ApiKey, ForwardBookmarks = true });
using var anon = new TerraScaleClient(new TerraScaleClientOptions { BaseUrl = new Uri(env.Url) });
using var edgeGru = new TerraScaleClient(new TerraScaleClientOptions
{
    BaseUrl = new Uri(env.EdgeUrl),
    Token = env.ApiKey,
    DefaultHeaders = new Dictionary<string, string>
    {
        ["X-Debug-Cf-Lat"] = "-23.55",
        ["X-Debug-Cf-Lon"] = "-46.63",
        ["X-Debug-Cf-Colo"] = "GRU",
    },
});
using var edgeFra = new TerraScaleClient(new TerraScaleClientOptions
{
    BaseUrl = new Uri(env.EdgeUrl),
    Token = env.ApiKey,
    DefaultHeaders = new Dictionary<string, string>
    {
        ["X-Debug-Cf-Lat"] = "50.11",
        ["X-Debug-Cf-Lon"] = "8.68",
        ["X-Debug-Cf-Colo"] = "FRA",
    },
});

try
{
    if (env.Wants("doc_api") || env.Wants("query_search") || env.Wants("transactions"))
    {
        await new DocBench(env, runner, gru).RunAsync();
    }
    if (env.Wants("realtime"))
    {
        await new RealtimeBench(env, runner, gru).RunAsync();
    }
    if (env.Wants("backups") || env.Wants("tiering") || env.Wants("files"))
    {
        await new StorageBench(env, runner, gru).RunAsync();
    }
    if (env.Wants("webhooks") || env.Wants("replication") || env.Wants("platform") || env.Wants("atlas_edge"))
    {
        await new ClusterBench(env, runner, gru, fra, edgeGru, edgeFra, anon).RunAsync();
    }
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    runner.RecordFailure("runner", "unhandled", ex);
}

Emitter.Report(env.Sdk, startedAt, runner.Rows);
return runner.Rows.Any(static row => row.Status == "failed") ? 1 : 0;
