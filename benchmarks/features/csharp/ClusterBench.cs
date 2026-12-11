using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class ClusterBench(
    BenchEnv env,
    BenchRunner runner,
    TerraScaleClient gru,
    TerraScaleClient fra,
    TerraScaleClient edgeGru,
    TerraScaleClient edgeFra,
    TerraScaleClient anon)
{
    public async Task RunAsync()
    {
        if (runner.Wants("webhooks"))
        {
            await RunWebhooksAsync();
        }
        if (runner.Wants("replication"))
        {
            await RunReplicationAsync();
        }
        if (runner.Wants("platform"))
        {
            await RunPlatformAsync();
        }
        if (runner.Wants("atlas_edge"))
        {
            await RunEdgeAsync();
        }
    }

    private async Task RunWebhooksAsync()
    {
        var db = gru.Database(env.ProjectId, env.MainDb);
        var col = db.Collection<WebhookItem>();
        var ready = await runner.SetupAsync("webhooks", "webhook_setup", async () =>
            Ok.CollectionOrExists(await col.CreateCollectionAsync(Fixtures.WebhookItemsSchema()), "create webhook_items"));
        if (!ready)
        {
            return;
        }
        var webhooks = gru.Webhooks(env.ProjectId);
        await using var receiver = WebhookReceiver.Start();
        string? webhookId = null;
        try
        {
            await runner.RunSafeAsync("webhooks", "webhook_e2e_delivery", async () =>
            {
                var created = Ok.Webhook(
                    await webhooks.CreateAsync(new CreateWebhookRequest(receiver.Url, [WebhookEventTypes.DocumentCreated], $"bench-{env.Slug}")),
                    "create webhook");
                webhookId = created.Id;
                receiver.Secret = created.Secret;
                var count = env.W("webhooks", "deliveries");
                var timeout = TimeSpan.FromMilliseconds(env.W("webhooks", "timeoutMs"));
                var issued = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
                var started = Stopwatch.GetTimestamp();
                for (var i = 0; i < count; i++)
                {
                    var marker = $"wh-{env.Slug}-{env.RunTag}-{i}";
                    issued[marker] = Stopwatch.GetTimestamp();
                    Ok.Doc(await col.InsertAsync(new WebhookItem(marker, i)), $"webhook insert {i}");
                }
                await Wait.UntilAsync(
                    () => issued.Keys.All(receiver.Received.ContainsKey),
                    timeout,
                    () => $"webhook delivery stalled at {issued.Keys.Count(receiver.Received.ContainsKey)}/{count}",
                    10);
                var samples = new List<double>(count);
                var last = started;
                var verified = 0;
                foreach (var (marker, t0) in issued)
                {
                    var rec = receiver.Received[marker];
                    samples.Add(Stats.Ms(t0, rec.At));
                    last = Math.Max(last, rec.At);
                    verified += rec.Verified ? 1 : 0;
                }
                Ok.Check(verified == count, $"expected {count} verified webhook signatures, got {verified}");
                return Stats.Latency(
                    "webhooks",
                    "webhook_e2e_delivery",
                    samples,
                    Stats.Ms(started, last),
                    count,
                    "deliveries",
                    new Dictionary<string, JsonNode?>
                    {
                        ["verified"] = verified,
                        ["deliveries"] = receiver.Deliveries,
                        ["duplicates"] = receiver.Duplicates,
                    });
            });
        }
        finally
        {
            if (webhookId is not null)
            {
                Emitter.Log($"    webhook cleanup: {Ok.WebhookDeleted(await webhooks.DeleteAsync(webhookId))}");
            }
        }

        await runner.RunSafeAsync("webhooks", "webhook_sig_reject", () => Task.FromResult(WebhookSigReject()));
    }

    private FeatureBenchRow WebhookSigReject()
    {
        var rounds = env.W("webhooks", "deliveries");
        var secret = $"whsec_{Fixtures.RandomWord(24)}";
        var wrongSecret = $"whsec_{Fixtures.RandomWord(24)}";
        var tolerance = TimeSpan.FromSeconds(300);
        var samples = new List<double>(rounds * 4);
        var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < rounds; i++)
        {
            var payload = Encoding.UTF8.GetBytes($"{{\"type\":\"document.created\",\"data\":{{\"document\":{{\"marker\":\"sig-{i}\"}}}}}}");
            var tampered = Encoding.UTF8.GetBytes($"{{\"type\":\"document.created\",\"data\":{{\"document\":{{\"marker\":\"sig-{i}-x\"}}}}}}");
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var header = WebhookSignature.Sign(secret, now, payload);
            var staleHeader = WebhookSignature.Sign(secret, now - 3600, payload);

            var t0 = Stopwatch.GetTimestamp();
            var valid = WebhookSignature.Verify(secret, header, payload, tolerance);
            samples.Add(Stats.Ms(t0));
            Ok.Check(Ok.WebhookVerified(valid), $"valid signature {i} rejected: {Ok.WebhookRejection(valid)}");

            Expect(rejections, samples, () => WebhookSignature.Verify(secret, header, tampered, tolerance), WebhookSignatureRejections.SignatureMismatch, $"tampered {i}");
            Expect(rejections, samples, () => WebhookSignature.Verify(wrongSecret, header, payload, tolerance), WebhookSignatureRejections.SignatureMismatch, $"wrong secret {i}");
            Expect(rejections, samples, () => WebhookSignature.Verify(secret, staleHeader, payload, tolerance), WebhookSignatureRejections.TimestampOutOfTolerance, $"stale {i}");
        }
        var extra = new Dictionary<string, JsonNode?> { ["rounds"] = rounds };
        foreach (var (reason, n) in rejections)
        {
            extra[reason] = n;
        }
        return Stats.Latency("webhooks", "webhook_sig_reject", samples, Stats.Ms(started), samples.Count, "verifies", extra);
    }

    private static void Expect(
        Dictionary<string, int> rejections,
        List<double> samples,
        Func<WebhookSignatureOutcome> verify,
        string expectedReason,
        string label)
    {
        var t0 = Stopwatch.GetTimestamp();
        var outcome = verify();
        samples.Add(Stats.Ms(t0));
        var reason = Ok.WebhookRejection(outcome);
        Ok.Check(!Ok.WebhookVerified(outcome), $"{label} signature was accepted");
        Ok.Check(reason == expectedReason, $"{label} rejected as {reason}, expected {expectedReason}");
        rejections[reason] = rejections.GetValueOrDefault(reason) + 1;
    }

    private async Task RunPlatformAsync()
    {
        await runner.RunSafeAsync("platform", "auth_login", async () =>
        {
            var count = env.W("platform", "logins");
            var samples = new List<double>(count);
            for (var i = 0; i < count; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                var auth = Ok.Login(await anon.Auth.LoginAsync(env.Email, env.Password, persistToken: false), $"login {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(auth.Token.Length > 0, $"login {i} empty token");
            }
            return Stats.Latency("platform", "auth_login", samples, samples.Sum(), count, "logins");
        });

        await runner.RunSafeAsync("platform", "discovery_read", async () =>
        {
            await BenchRunner.WarmAsync(2, async k => Ok.Discovery(await gru.Discovery.GetDiscoveryAsync(), $"warm discovery {k}"));
            var count = env.W("platform", "discoveryCount");
            var samples = new List<double>(count);
            var regions = 0;
            for (var i = 0; i < count; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                var disc = Ok.Discovery(await gru.Discovery.GetDiscoveryAsync(), $"discovery {i}");
                samples.Add(Stats.Ms(t0));
                regions = disc.Regions.Count;
                Ok.Check(regions > 0, $"discovery {i} returned no regions");
            }
            return Stats.Latency(
                "platform",
                "discovery_read",
                samples,
                samples.Sum(),
                count,
                "reads",
                new Dictionary<string, JsonNode?> { ["regions"] = regions });
        });

        await runner.RunSafeAsync("platform", "analytics_read", async () =>
        {
            await BenchRunner.WarmAsync(2, async k => Ok.Analytics(await gru.Analytics.GetAnalyticsAsync(env.ProjectId, AnalyticsRange.LastHour), $"warm analytics {k}"));
            var count = env.W("platform", "analyticsCount");
            var samples = new List<double>(count);
            for (var i = 0; i < count; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                var an = Ok.Analytics(await gru.Analytics.GetAnalyticsAsync(env.ProjectId, AnalyticsRange.LastHour), $"analytics {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(an.ProjectId == env.ProjectId, $"analytics {i} project mismatch {an.ProjectId}");
            }
            return Stats.Latency("platform", "analytics_read", samples, samples.Sum(), count, "reads");
        });
    }

    private async Task RunEdgeAsync()
    {
        var gruCol = edgeGru.Database(env.ProjectId, env.ReplDb).Collection<ReplOrder>();
        var fraCol = edgeFra.Database(env.ProjectId, env.ReplDb).Collection<ReplOrder>();
        var ready = await runner.SetupAsync("atlas_edge", "edge_setup", async () =>
            Ok.CollectionOrExists(await gruCol.CreateCollectionAsync(Fixtures.ReplOrdersSchema()), "edge create repl_orders"));
        if (!ready)
        {
            return;
        }
        var ids = new List<string>();

        await runner.RunSafeAsync("atlas_edge", "edge_sdk_write", async () =>
        {
            await BenchRunner.WarmAsync(2, async k =>
                Ok.Doc(await gruCol.InsertAsync(new ReplOrder($"edge-warm-{env.Slug}-{env.RunTag}-{k}", "edge-gru", k)), $"warm edge write {k}"));
            var writes = env.W("atlas", "edgeSdkWrites");
            var samples = new List<double>(writes);
            for (var i = 0; i < writes; i++)
            {
                var order = new ReplOrder($"edge-{env.Slug}-{env.RunTag}-{i}", "edge-gru", i);
                var t0 = Stopwatch.GetTimestamp();
                var doc = Ok.Doc(await gruCol.InsertAsync(order), $"edge write {i}");
                samples.Add(Stats.Ms(t0));
                ids.Add(doc.Id);
            }
            return Stats.Latency("atlas_edge", "edge_sdk_write", samples, samples.Sum(), writes, "writes");
        });

        await runner.RunSafeAsync("atlas_edge", "edge_sdk_read", async () =>
        {
            Ok.Check(ids.Count > 0, "edge_sdk_read needs docs from edge_sdk_write");
            var reads = env.W("atlas", "edgeSdkReads");
            edgeFra.SetBookmark(edgeGru.LastBookmark);
            await BenchRunner.WarmAsync(2, async k =>
                Ok.Doc(await (k % 2 == 0 ? gruCol : fraCol).GetAsync(ids[0]), $"warm edge read {k}"));
            var samples = new List<double>(reads);
            var gruReads = 0;
            var fraReads = 0;
            for (var i = 0; i < reads; i++)
            {
                var id = ids[i % ids.Count];
                var viaGru = i % 2 == 0;
                var target = viaGru ? gruCol : fraCol;
                var t0 = Stopwatch.GetTimestamp();
                var doc = Ok.Doc(await target.GetAsync(id), $"edge read {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(doc.Id == id, $"edge read id mismatch {doc.Id}");
                gruReads += viaGru ? 1 : 0;
                fraReads += viaGru ? 0 : 1;
            }
            return Stats.Latency(
                "atlas_edge",
                "edge_sdk_read",
                samples,
                samples.Sum(),
                reads,
                "reads",
                new Dictionary<string, JsonNode?> { ["gruReads"] = gruReads, ["fraReads"] = fraReads });
        });
    }
}
