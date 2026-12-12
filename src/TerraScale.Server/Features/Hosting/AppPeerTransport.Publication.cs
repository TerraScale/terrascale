using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppPeerTransport
{
    private sealed record Publication(AppKey Key, AppRelease Release, byte[] Package);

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
        AppKey key, AppRelease release, byte[] package, string? writerNode, CancellationToken ct)
    {
        var owner = CatalogNode();
        if (owner == server.Node)
        {
            return await InsertFirstAsync(key, release, package, writerNode, ct);
        }
        if (owner is null || discovery.Find(owner) is not { } peer || !discovery.IsReachable(owner))
        {
            return CatalogUnavailable;
        }
        using var request = CreateRequest(peer, HttpMethod.Post, "/publish");
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Publication(key, release, package), HostingJson.Options));
        var started = time.GetTimestamp();
        using var timer = new CancellationTokenSource(replication.RpcTimeout, time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            using var result = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (result.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return CatalogFull;
            }
            if (result.StatusCode == HttpStatusCode.BadRequest)
            {
                return HostingError.Invalid("The application catalog authority rejected the publication.");
            }
            if (result.StatusCode == HttpStatusCode.NotFound)
            {
                return HostingError.Missing();
            }
            if (result.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                await result.Content.LoadIntoBufferAsync(64 * 1024, timeout.Token);
                var bytes = await result.Content.ReadAsByteArrayAsync(timeout.Token);
                if (bytes.Length > 0 && JsonSerializer.Deserialize<HostingError>(bytes, HostingJson.Options) is { Code: "app_catalog_unavailable" } unavailable)
                {
                    return unavailable;
                }
                return CatalogPending;
            }
            if (result.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.Conflict)
                || !await coordinator.PullSystemFromPeerAsync(peer.Node, timeout.Token))
            {
                return CatalogPending;
            }
            if (result.StatusCode == HttpStatusCode.Created
                && TryReadBookmark(result.Headers, out var bookmark)
                && publishedBookmark.Value is { } slot)
            {
                slot.Bookmark = bookmark;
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
            && error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (error is not JsonException)
            {
                discovery.RecordFailure(peer.Node, error.Message, started);
            }
            return CatalogPending;
        }
    }

    private async Task ReceivePublicationAsync(HttpContext context, PeerDescriptor peer)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        if (CatalogNode() != server.Node)
        {
            await WriteMutationErrorAsync(context, CatalogUnavailable);
            return;
        }
        if (request.ContentLength is not (> 0 and <= 2 * HostingLimits.MaxPackageBytes))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = 2 * HostingLimits.MaxPackageBytes;
        }
        Publication? publication;
        try
        {
            publication = await JsonSerializer.DeserializeAsync<Publication>(request.Body, HostingJson.Options, ct);
        }
        catch (Exception error) when (error is JsonException or BadHttpRequestException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (publication is not { Key: { } key, Release: { } release, Package: { Length: > 0 and <= HostingLimits.MaxPackageBytes } package }
            || !AppOrigins.IsValidName(key.Name) || !AppOrigins.IsValidVersion(release.Version)
            || key.ProjectId is not { Length: 26 } || !regions.AcceptsPublication(release.Placement, peer.Node)
            || AppBundles.Unpack(package) is not { } component
            || component.Length != release.Bytes || AppBundles.Digest(component) != release.Version)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!await coordinator.PullSystemFromPeerAsync(peer.Node, ct))
        {
            await WriteMutationErrorAsync(context, CatalogUnavailable);
            return;
        }
        var writer = release.Placement is null ? null : peer.Node;
        var slot = coordinator.BeginCommitScope();
        var inserted = await InsertFirstAsync(key, release, package, writer, ct);
        switch (inserted)
        {
            case AppRecord:
                if (slot.Resolve(SystemStore.SystemDb) is { } bookmark)
                {
                    response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = bookmark.Format();
                }
                response.StatusCode = StatusCodes.Status201Created;
                break;
            case HostingError { Code: "app_limit" }:
                response.StatusCode = StatusCodes.Status429TooManyRequests;
                break;
            case HostingError { Status: 404 }:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
            case HostingError { Status: 409 }:
                response.StatusCode = StatusCodes.Status409Conflict;
                break;
            case HostingError { Code: "app_catalog_unavailable" }:
                await WriteMutationErrorAsync(context, CatalogUnavailable);
                break;
            case HostingError:
                response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                break;
        }
    }

    private async ValueTask<AppRecordResult> InsertFirstAsync(
        AppKey key, AppRelease release, byte[] package, string? writer, CancellationToken ct)
    {
        using var gate = await publicationGates.AcquireAsync(key.ProjectId, ct);
        return await catalog.ListAsync(key.ProjectId, ct) switch
        {
            AppRecords records when records.Items.Any(r => r.Key == key) => HostingError.Conflict(),
            AppRecords records when records.Items.Count >= HostingLimits.MaxApps => CatalogFull,
            AppRecords => await WriteFirstAsync(key, release, package, writer, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<AppRecordResult> WriteFirstAsync(
        AppKey key, AppRelease release, byte[] package, string? writer, CancellationToken ct)
    {
        if (await bundles.PutAsync(key, release.Version, package, ct) is HostingError)
        {
            return CatalogUnavailable;
        }
        var saved = await catalog.SaveAsync(key, [release], null, writer, ct);
        if (saved is HostingError)
        {
            await bundles.DeleteAsync(key, release.Version, CancellationToken.None);
        }
        return saved;
    }
}
