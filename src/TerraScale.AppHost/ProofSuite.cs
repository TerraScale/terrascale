using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.AppHost;

internal sealed partial class ProofSuite(
    DistributedApplication app,
    ClusterLayout layout,
    WanLatencyProxy proxy,
    ProofClient client,
    TimeProvider timeProvider)
{
    private const string GeoDatabase = "geo";
    private const string OutageDatabase = "ledger";
    private const int StatePageSize = 1000;

    private static readonly TimeSpan VisibilityPollInterval = TimeSpan.FromMilliseconds(2);

    private static readonly string[] Vocabulary =
    [
        "invoice", "shipment", "warehouse", "customer", "settlement", "payment", "refund", "ledger", "account", "transfer",
        "region", "replica", "frankfurt", "saopaulo", "sanjose", "latency", "consistency", "snapshot", "anti-entropy", "cursor",
        "order", "pending", "approved", "rejected", "captured", "authorized", "currency", "brl", "eur", "usd",
        "priority", "standard", "express", "fulfilment", "carrier", "tracking", "delivered", "returned", "damaged", "insured",
        "note", "customer-service", "escalation", "resolved", "follow-up", "audit", "compliance", "retention", "gdpr", "lgpd",
    ];

    private readonly ProofChecks _checks = new();
    private string _projectId = string.Empty;

    private RegionNode Gru => layout["gru-1"];

    private RegionNode Fra => layout["fra-1"];

    private RegionNode Sjc => layout["sjc-1"];

    private bool Wan => layout.WanRoutes.Count > 0;

    private TimeSpan ConvergenceTimeout => Wan ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(30);

    public async Task<ProofReport> RunAsync(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var startedAt = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        Section($"TerraScale 3-region Aspire proof of work — {(Wan ? "simulated inter-continental WAN" : "loopback")}");
        foreach (var node in layout.Nodes)
        {
            Console.WriteLine($"  {node.Node,-6} {node.Spec.City,-10} api={node.ApiUrl}  peers={LocalCluster.PeersFile(layout, node)}");
        }

        foreach (var route in layout.WanRoutes)
        {
            Console.WriteLine($"  WAN {route.FromNode} → {route.ToNode}: 127.0.0.1:{route.ListenPort} → :{route.TargetPort} one-way {route.OneWay.TotalMilliseconds:0}ms ±{RegionTopology.Jitter.TotalMilliseconds:0}ms");
        }

        var ready = await SetupAsync(cancellationToken);
        DirectionalReport? directional = null;
        StormReport? storm = null;
        ConflictReport? conflict = null;
        OutageReport? outage = null;
        SnapshotWireReport? snapshot = null;
        IReadOnlyList<CodecResult> codecs = [];
        ClusterWireTelemetry? telemetry = null;
        ClusterWireTelemetry? telemetryAfterCatchUp = null;
        if (ready)
        {
            directional = await RunDirectionalAsync(cancellationToken);
            storm = await RunStormAsync(cancellationToken);
            conflict = await RunConflictAsync(cancellationToken);
            telemetry = await RunTelemetryAsync("before outage: directional + storm + LWW traffic", cancellationToken);
            outage = await RunOutageAsync(cancellationToken);
            telemetryAfterCatchUp = await RunTelemetryAsync($"after outage catch-up ({Sjc.Node} counters restart with its process)", cancellationToken);
            var captured = await RunSnapshotWireAsync(cancellationToken);
            snapshot = captured.Report;
            codecs = await RunCodecShootoutAsync(captured.RawSnapshot, cancellationToken);
        }

        var report = new ProofReport(
            Wan ? "wan" : "loopback",
            startedAt,
            Math.Round(timeProvider.GetElapsedTime(started).TotalSeconds, 2),
            [.. layout.Nodes.Select(static n => n.Node)],
            directional,
            storm,
            conflict,
            outage,
            snapshot,
            codecs,
            telemetry,
            telemetryAfterCatchUp,
            proxy.Snapshot(),
            _checks.Results,
            ready && _checks.Passed);
        ProofPrinter.Print(report);
        return report;
    }

    private async Task<bool> SetupAsync(CancellationToken cancellationToken)
    {
        Section("Setup — tenant, project, databases and collections on gru-1");
        var email = $"proof-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5))}@terrascale.test";
        var register = await client.PostAsync(Gru, "/auth/register", new JsonObject
        {
            ["email"] = email,
            ["password"] = "Pr00f-Of-W0rk-Passw0rd!",
            ["name"] = "Aspire Proof",
        }, cancellationToken);
        if (!_checks.Check("setup", register.Status == 201 && Json.Str(register.Json, "token") is not null, "register user on gru-1", register.Describe()))
        {
            return false;
        }

        client.Token = Json.Str(register.Json, "token");
        var project = await client.PostAsync(Gru, "/projects", new JsonObject { ["name"] = "proof" }, cancellationToken);
        if (!_checks.Check("setup", project.Status == 201, "create project", project.Describe()))
        {
            return false;
        }

        _projectId = Json.Str(project.Json, "id") ?? string.Empty;
        var geo = await client.PostAsync(Gru, $"/projects/{_projectId}/databases", new JsonObject { ["name"] = GeoDatabase }, cancellationToken);
        if (!_checks.Check("setup", geo.Status == 201, $"create database {GeoDatabase}", geo.Describe()))
        {
            return false;
        }

        var collections = new (string Name, JsonObject Definition)[]
        {
            ("events", SchemaCollection("events", ("origin", "Text", true), ("seq", "Whole", true), ("payload", "Text", false))),
            ("notes", SchemalessCollection("notes")),
            ("storm_schema", SchemaCollection("storm_schema", ("origin", "Text", true), ("n", "Whole", true), ("payload", "Text", false))),
            ("storm_free", SchemalessCollection("storm_free")),
            ("conflicts", SchemaCollection("conflicts", ("title", "Text", true), ("body", "Text", true))),
        };
        string? bookmark = null;
        foreach (var (name, definition) in collections)
        {
            var created = await client.PostAsync(Gru, $"{DbPath(GeoDatabase)}/collections", definition, cancellationToken);
            if (!_checks.Check("setup", created.Status == 201, $"create collection {name}", created.Describe()))
            {
                return false;
            }

            bookmark = created.Bookmark;
        }

        foreach (var remote in new[] { Fra, Sjc })
        {
            var listed = await client.SendAsync(remote, HttpMethod.Get, $"{DbPath(GeoDatabase)}/collections", new ProofRequest(Bookmark: bookmark), cancellationToken);
            var count = Json.Array(listed.Json, "items").Count;
            if (!_checks.Check("setup", listed.Status == 200 && count == collections.Length, $"{remote.Node} sees {collections.Length} collections via causal bookmark", $"{count} collections in {listed.ElapsedMs:0.0}ms"))
            {
                return false;
            }
        }

        return true;
    }

    private string DbPath(string database) => $"/projects/{_projectId}/databases/{database}";

    private string DatabaseKey(string database) => $"p_{_projectId}_{database}";

    private IEnumerable<RegionNode> Others(RegionNode node) =>
        layout.Nodes.Where(n => !ReferenceEquals(n, node));

    private static JsonObject SchemaCollection(string name, params (string Name, string Type, bool Required)[] fields)
    {
        var array = new JsonArray();
        foreach (var (fieldName, type, required) in fields)
        {
            array.Add(new JsonObject { ["name"] = fieldName, ["type"] = type, ["required"] = required });
        }

        return new JsonObject
        {
            ["name"] = name,
            ["mode"] = "Schema",
            ["fields"] = array,
            ["indexes"] = new JsonArray(),
            ["relations"] = new JsonArray(),
        };
    }

    private static JsonObject SchemalessCollection(string name) =>
        new()
        {
            ["name"] = name,
            ["mode"] = "Schemaless",
            ["fields"] = new JsonArray(),
            ["indexes"] = new JsonArray(),
            ["relations"] = new JsonArray(),
        };

    private static string Sentence(Random random, int words)
    {
        var builder = new StringBuilder(words * 9);
        for (var i = 0; i < words; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(random.Next(10) == 0
                ? Convert.ToHexStringLower(BitConverter.GetBytes(random.NextInt64()))
                : Vocabulary[random.Next(Vocabulary.Length)]);
        }

        return builder.ToString();
    }

    private async Task<double?> WaitVisibleAsync(RegionNode node, string path, long since, TimeSpan timeout, CancellationToken cancellationToken)
    {
        while (timeProvider.GetElapsedTime(since) < timeout)
        {
            var read = await client.GetAsync(node, path, cancellationToken);
            if (read.Status == 200)
            {
                return timeProvider.GetElapsedTime(since).TotalMilliseconds;
            }

            await Task.Delay(VisibilityPollInterval, timeProvider, cancellationToken);
        }

        return null;
    }

    private async Task<NodeState> ReadStateAsync(RegionNode node, string database, IReadOnlyList<string> collections, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        foreach (var collection in collections)
        {
            var offset = 0;
            while (true)
            {
                var query = await client.PostAsync(node, $"{DbPath(database)}/collections/{collection}/query", new JsonObject { ["limit"] = StatePageSize, ["offset"] = offset }, cancellationToken);
                if (query.Status != 200)
                {
                    return new NodeState(node.Node, -1, $"HTTP {query.Status}");
                }

                var items = Json.Array(query.Json, "items");
                foreach (var item in items)
                {
                    lines.Add($"{collection}|{Json.Str(item, "id")}|{Json.Str(item, "updatedAt")}|{Canonical(Json.Walk(item, "data"))}");
                }

                offset += items.Count;
                var total = Json.Long(query.Json, "total") ?? offset;
                if (items.Count == 0 || offset >= total)
                {
                    break;
                }
            }
        }

        lines.Sort(StringComparer.Ordinal);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return new NodeState(node.Node, lines.Count, Convert.ToHexStringLower(hash));
    }

    private async Task<(double? ElapsedMs, IReadOnlyList<NodeState> States)> ConvergeAsync(
        string database,
        IReadOnlyList<string> collections,
        int expectedCount,
        long since,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<NodeState> states = [];
        while (timeProvider.GetElapsedTime(since) < ConvergenceTimeout)
        {
            states = await Task.WhenAll(layout.Nodes.Select(n => ReadStateAsync(n, database, collections, cancellationToken)));
            if (states.All(s => s.Count == expectedCount) && states.Select(static s => s.Sha256).Distinct(StringComparer.Ordinal).Count() == 1)
            {
                return (timeProvider.GetElapsedTime(since).TotalMilliseconds, states);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeProvider, cancellationToken);
        }

        return (null, states);
    }

    private static string Canonical(JsonElement? element)
    {
        if (element is not { } value)
        {
            return "null";
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, value);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }

            writer.WriteEndObject();
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                WriteCanonical(writer, item);
            }

            writer.WriteEndArray();
            return;
        }

        element.WriteTo(writer);
    }

    private static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine($"━━ {title}");
    }
}
