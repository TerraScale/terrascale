using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppPeerTransport
{
    internal const string Refreshing = "app_catalog_refreshing";
    private static readonly HostingError Applied = new(503, Refreshing,
        "The writer applied the operation. The local catalog is catching up. Check status before making another change.");

    private static readonly HostingError Unconfirmed = new(503, "app_outcome_unconfirmed",
        "The primary could not confirm the operation. Check its outcome before retrying.");

    internal async ValueTask<AppMutationOutcome> ManageAsync(
        AppService apps, AppMutation command, CausalBookmark? inboundBookmark, CancellationToken ct)
    {
        var lookup = await LookupForManagementAsync(command.Key, ct);
        AppPlanResult route = lookup switch
        {
            AppRecord current => regions.Route(current, command.Deploy?.Placement),
            HostingError { Status: 404 } when command.Deploy is { } deploy => regions.Route(null, deploy.Placement),
            HostingError error => error,
        };
        return route switch
        {
            HostingError error => new AppMutationOutcome(error),
            AppPlan { Placement: { } placement, WriterNode: { } node } when node != server.Node =>
                await SendMutationAsync(
                    command.Deploy is { Placement: null } deploy
                        ? command with { Deploy = deploy with { Placement = placement } }
                        : command,
                    node, placement, inboundBookmark, ct),
            AppPlan plan => await ApplyLocalAsync(apps, command, plan.Placement, ct),
        };
    }

    private async ValueTask<AppRecordResult> LookupForManagementAsync(AppKey key, CancellationToken ct)
    {
        var current = await catalog.GetAsync(key, ct);
        if (current is not HostingError { Status: 404 })
        {
            return current;
        }
        var owner = CatalogNode();
        if (owner == server.Node)
        {
            return current;
        }
        if (owner is null || !await TryPullSystemAsync(owner, ct))
        {
            return CatalogUnavailable;
        }
        return await catalog.GetAsync(key, ct);
    }

    private async ValueTask<AppMutationOutcome> ApplyLocalAsync(
        AppService apps, AppMutation command, AppPlacement? placement, CancellationToken ct)
    {
        var box = new PublishedBookmarkSlot();
        var previous = publishedBookmark.Value;
        publishedBookmark.Value = box;
        try
        {
            var execution = await command.ApplyAsync(apps, ct);
            return new AppMutationOutcome(execution.Result, box.Bookmark, execution.DatabaseKey, placement);
        }
        finally
        {
            publishedBookmark.Value = previous;
        }
    }

    private async ValueTask<AppMutationOutcome> SendMutationAsync(
        AppMutation command, string writer, AppPlacement placement, CausalBookmark? inboundBookmark, CancellationToken ct)
    {
        if (discovery.Find(writer) is not { } peer || DatabaseRegions.NormalizeRegion(peer.Region) != placement.PrimaryRegion
            || !discovery.IsReachable(writer))
        {
            return new AppMutationOutcome(AppRegions.Unavailable(placement));
        }
        using var request = CreateRequest(peer, HttpMethod.Post, "/manage");
        if (inboundBookmark is { } inbound)
        {
            request.Headers.Add(ReplicationBookmarkMiddleware.BookmarkHeader, inbound.Format());
        }
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(command, HostingJson.Options));
        var started = time.GetTimestamp();
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(60), time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await response.Content.LoadIntoBufferAsync(4 * HostingLimits.MaxPackageBytes, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var error = JsonSerializer.Deserialize<HostingError>(bytes, HostingJson.Options);
                return new AppMutationOutcome(
                    error is { Status: >= 400 and <= 599, Code.Length: > 0, Message.Length: > 0 }
                    && error.Status == (int)response.StatusCode ? error : Unconfirmed);
            }
            CausalBookmark? writerBookmark = TryReadBookmark(response.Headers, out var parsedBookmark) ? parsedBookmark : null;
            if (command.Invoke is not null)
            {
                return JsonSerializer.Deserialize<InvokeAppResponse>(bytes, HostingJson.Options) is { Body: not null } invocation
                    && AppOrigins.IsValidVersion(invocation.Version)
                    ? new AppMutationOutcome(invocation, writerBookmark, Placement: placement)
                    : new AppMutationOutcome(Unconfirmed);
            }

            if (command.Delete)
            {
                if (JsonSerializer.Deserialize<DeletedAppResponse>(bytes, HostingJson.Options) is not { } deleted || deleted.Id != command.Key.Name)
                {
                    return new AppMutationOutcome(Unconfirmed);
                }
                return await ConfirmAsync(peer.Node, writerBookmark?.OriginNode, command.Key, null, timeout.Token)
                    ? new AppMutationOutcome(deleted, writerBookmark, Placement: placement)
                    : new AppMutationOutcome(Applied);
            }
            if (JsonSerializer.Deserialize<HostedAppInfo>(bytes, HostingJson.Options) is not { } app
                || app.ProjectId != command.Key.ProjectId || app.Name != command.Key.Name || !AppOrigins.IsValidVersion(app.Version))
            {
                return new AppMutationOutcome(Unconfirmed);
            }
            return await ConfirmAsync(peer.Node, writerBookmark?.OriginNode, command.Key, app.Version, timeout.Token)
                ? new AppMutationOutcome(app with { Url = origins.Url(command.Key) }, writerBookmark, Placement: placement)
                : new AppMutationOutcome(Applied);
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (error is not JsonException)
            {
                discovery.RecordFailure(peer.Node, error.Message, started);
            }
            return new AppMutationOutcome(Unconfirmed);
        }
    }

    private async ValueTask<bool> ConfirmAsync(string writer, string? originNode, AppKey key, string? version, CancellationToken ct)
    {
        if (!await TryPullSystemAsync(writer, ct))
        {
            return false;
        }
        if (await MatchesCatalogAsync(writer, key, version, ct))
        {
            return true;
        }
        if (originNode is { Length: > 0 } && originNode != server.Node && originNode != writer
            && await TryPullSystemAsync(originNode, ct))
        {
            return await MatchesCatalogAsync(writer, key, version, ct);
        }
        return false;
    }

    private async ValueTask<bool> MatchesCatalogAsync(string writer, AppKey key, string? version, CancellationToken ct) =>
        await catalog.GetAsync(key, ct) switch
        {
            AppRecord current => current.WriterNode == writer && current.Version == version,
            HostingError error => version is null && error.Status == StatusCodes.Status404NotFound,
        };

    private async Task ReceiveMutationAsync(HttpContext context, PeerDescriptor peer)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (request.ContentLength is not (> 0 and <= 2 * HostingLimits.MaxPackageBytes))
        {
            await WriteMutationErrorAsync(context, HostingError.Invalid("Supply a valid application operation within size limits."));
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = 2 * HostingLimits.MaxPackageBytes;
        }
        AppMutation? command;
        try
        {
            command = await JsonSerializer.DeserializeAsync<AppMutation>(request.Body, HostingJson.Options, ct);
        }
        catch (BadHttpRequestException error)
        {
            var failure = error.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? new HostingError(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Supply a valid application operation within size limits.")
                : HostingError.Invalid("Supply a valid application operation.");
            await WriteMutationErrorAsync(context, failure);
            return;
        }
        catch (JsonException)
        {
            await WriteMutationErrorAsync(context, HostingError.Invalid("Supply a valid application operation."));
            return;
        }
        if (command is null)
        {
            await WriteMutationErrorAsync(context, HostingError.Invalid("Supply a valid application operation."));
            return;
        }
        if (command.Validate() is { } invalid)
        {
            await WriteMutationErrorAsync(context, invalid);
            return;
        }
        if (!await coordinator.PullSystemFromPeerAsync(peer.Node, ct))
        {
            await WriteMutationErrorAsync(context, HostingError.Storage());
            return;
        }
        if (TryReadBookmark(request, out var inbound))
        {
            if (coordinator.ShouldWaitForBookmark(SystemStore.SystemDb, inbound))
            {
                await coordinator.WaitForBookmarkAsync(SystemStore.SystemDb, inbound, ct);
            }
            if (command.Invoke is not null
                && await catalog.GetAsync(command.Key, ct) is AppRecord { Releases: [{ Database: { } db }, ..] })
            {
                var dbKey = SystemStore.ProjectDbKey(command.Key.ProjectId, db.Name);
                if (coordinator.ShouldWaitForBookmark(dbKey, inbound))
                {
                    await coordinator.WaitForBookmarkAsync(dbKey, inbound, ct);
                }
            }
        }

        var apps = context.RequestServices.GetRequiredService<AppService>();
        var slot = coordinator.BeginCommitScope();
        var box = new PublishedBookmarkSlot();
        var previous = publishedBookmark.Value;
        publishedBookmark.Value = box;
        AppMutationExecution execution;
        try
        {
            execution = await command.ApplyAsync(apps, ct);
        }
        finally
        {
            publishedBookmark.Value = previous;
        }
        if (execution.Result is not HostingError)
        {
            var written = box.Bookmark
                ?? (execution.DatabaseKey is { Length: > 0 } dbKey ? slot.Resolve(dbKey) : null)
                ?? slot.Resolve(SystemStore.SystemDb);
            if (written is { } bookmark)
            {
                context.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = bookmark.Format();
            }
        }
        var response = execution.Result switch
        {
            HostedAppInfo app => Results.Json(app, HostingJson.Options),
            InvokeAppResponse invoked => Results.Json(invoked, HostingJson.Options),
            DeletedAppResponse deleted => Results.Json(deleted, HostingJson.Options),
            HostingError error => Results.Json(error, HostingJson.Options, statusCode: error.Status),
        };
        await response.ExecuteAsync(context);
    }

    private static Task WriteMutationErrorAsync(HttpContext context, HostingError error) =>
        Results.Json(error, HostingJson.Options, statusCode: error.Status).ExecuteAsync(context);
}
