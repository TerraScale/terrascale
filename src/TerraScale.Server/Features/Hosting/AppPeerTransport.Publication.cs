using System.Net;
using System.Text.Json;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppPeerTransport
{
    private sealed record Publication(AppKey Key, AppRelease Release);

    private readonly string? configuredCatalog = Environment.GetEnvironmentVariable("TS_APPS_CATALOG_NODE")?.Trim();
    private readonly KeyedGatePool publicationGates = new();
    private static readonly HostingError CatalogUnavailable =
        new(503, "app_catalog_unavailable", "The application catalog authority is unavailable.");
    private static readonly HostingError CatalogPending =
        new(503, "app_catalog_pending", "The deployment outcome is not confirmed. Check application status before retrying.");
    private static readonly HostingError CatalogFull =
        new(409, "app_limit", $"A project can host up to {HostingLimits.MaxApps} apps.");

    private string? CatalogNode()
    {
        if (!string.IsNullOrEmpty(configuredCatalog))
        {
            return configuredCatalog;
        }
        if (replication.PeersFilePath is not null && !server.IsLocalDev)
        {
            return null;
        }
        var peers = discovery.GetPeers();
        if (discovery.IsConfigured && peers.Count == 0)
        {
            return null;
        }
        return peers.Select(p => p.Node).Append(server.Node).Min(StringComparer.Ordinal);
    }

    internal async ValueTask<AppRecordResult> PublishAsync(
        AppKey key, AppRelease release, string? writerNode, CancellationToken ct)
    {
        var owner = CatalogNode();
        if (owner == server.Node)
        {
            return await InsertFirstAsync(key, release, writerNode, ct);
        }
        if (owner is null || discovery.Find(owner) is not { } peer || !discovery.IsReachable(owner))
        {
            return CatalogUnavailable;
        }
        using var request = CreateRequest(peer, HttpMethod.Post, "/publish");
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Publication(key, release), HostingJson.Options));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(replication.RpcTimeout);
        try
        {
            using var result = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (result.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return CatalogFull;
            }
            if (result.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.Conflict)
                || !await coordinator.PullSystemFromPeerAsync(peer.Node, timeout.Token))
            {
                return CatalogPending;
            }
            var current = await catalog.GetAsync(key, timeout.Token);
            return current switch
            {
                AppRecord when result.StatusCode == HttpStatusCode.Conflict => HostingError.Conflict(),
                AppRecord record when record.Version == release.Version && record.WriterNode == writerNode
                    && AppRegions.Equivalent(record.Placement, release.Placement) => record,
                AppRecord or HostingError => CatalogPending,
            };
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or OperationCanceledException)
        {
            return CatalogPending;
        }
    }

    private async Task ReceivePublicationAsync(HttpContext context, PeerDescriptor peer)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        if (CatalogNode() != server.Node || request.ContentLength is not (> 0 and <= 16384))
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        Publication? publication;
        try
        {
            publication = await JsonSerializer.DeserializeAsync<Publication>(request.Body, HostingJson.Options, ct);
        }
        catch (JsonException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (publication is not { Key: { } key, Release: { } release } || !AppOrigins.IsValidName(key.Name)
            || !AppOrigins.IsValidVersion(release.Version) || key.ProjectId is not { Length: 26 }
            || !regions.AcceptsPublication(release.Placement, peer.Node))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!await coordinator.PullSystemFromPeerAsync(peer.Node, ct) || !await BundleReadyAsync(key, release, ct))
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var writer = release.Placement is null ? null : peer.Node;
        response.StatusCode = await InsertFirstAsync(key, release, writer, ct) switch
        {
            AppRecord => StatusCodes.Status201Created,
            HostingError { Code: "app_limit" } => StatusCodes.Status429TooManyRequests,
            HostingError { Status: 409 } => StatusCodes.Status409Conflict,
            HostingError => StatusCodes.Status503ServiceUnavailable,
        };
    }

    private async ValueTask<bool> BundleReadyAsync(AppKey key, AppRelease release, CancellationToken ct) =>
        await bundles.GetAsync(key, release.Version, ct) switch
        {
            byte[] component => component.Length == release.Bytes,
            HostingError => false,
        };

    private async ValueTask<AppRecordResult> InsertFirstAsync(
        AppKey key, AppRelease release, string? writer, CancellationToken ct)
    {
        using var gate = await publicationGates.AcquireAsync(key.ProjectId, ct);
        return await catalog.ListAsync(key.ProjectId, ct) switch
        {
            AppRecords records when records.Items.Any(r => r.Key == key) => HostingError.Conflict(),
            AppRecords records when records.Items.Count >= HostingLimits.MaxApps => CatalogFull,
            AppRecords => await catalog.SaveAsync(key, [release], null, writer, ct),
            HostingError error => error,
        };
    }
}
