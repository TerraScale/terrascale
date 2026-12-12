using System.Net;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class AppPeerTransport
{
    private static readonly HostingError Unconfirmed = new(503, "app_outcome_unconfirmed",
        "The primary could not confirm the operation. Check its outcome before retrying.");

    internal async ValueTask<AppMutationResult> ManageAsync(AppService apps, AppMutation command, CancellationToken ct)
    {
        AppPlanResult route = await catalog.GetAsync(command.Key, ct) switch
        {
            AppRecord current => regions.Route(current, command.Deploy?.Placement),
            HostingError { Status: 404 } when command.Deploy is { } deploy => regions.Route(null, deploy.Placement),
            HostingError error => error,
        };
        return route switch
        {
            HostingError error => error,
            AppPlan { Placement: { } placement, WriterNode: { } node } when node != server.Node =>
                await SendMutationAsync(command, node, placement, ct),
            AppPlan => await command.ApplyAsync(apps, ct),
        };
    }

    private async ValueTask<AppMutationResult> SendMutationAsync(AppMutation command, string writer, AppPlacement placement, CancellationToken ct)
    {
        if (discovery.Find(writer) is not { } peer || DatabaseRegions.NormalizeRegion(peer.Region) != placement.PrimaryRegion
            || !discovery.IsReachable(writer))
        {
            return AppRegions.Unavailable(placement);
        }
        using var request = CreateRequest(peer, HttpMethod.Post, "/manage");
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(command, HostingJson.Options));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await response.Content.LoadIntoBufferAsync(4 * HostingLimits.MaxPackageBytes, timeout.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var error = JsonSerializer.Deserialize<HostingError>(bytes, HostingJson.Options);
                return error is { Status: >= 400 and <= 599, Code.Length: > 0, Message.Length: > 0 }
                    && error.Status == (int)response.StatusCode ? error : Unconfirmed;
            }
            if (command.Invoke is not null)
            {
                return JsonSerializer.Deserialize<InvokeAppResponse>(bytes, HostingJson.Options) is { Body: not null } invocation
                    && AppOrigins.IsValidVersion(invocation.Version) ? invocation : Unconfirmed;
            }

            if (command.Delete)
            {
                if (JsonSerializer.Deserialize<DeletedAppResponse>(bytes, HostingJson.Options) is not { } deleted || deleted.Id != command.Key.Name)
                {
                    return Unconfirmed;
                }
                await coordinator.PullSystemFromPeerAsync(peer.Node, timeout.Token);
                return deleted;
            }
            if (JsonSerializer.Deserialize<HostedAppInfo>(bytes, HostingJson.Options) is not { } app
                || app.ProjectId != command.Key.ProjectId || app.Name != command.Key.Name || !AppOrigins.IsValidVersion(app.Version))
            {
                return Unconfirmed;
            }
            await coordinator.PullSystemFromPeerAsync(peer.Node, timeout.Token);
            return app with { Url = origins.Url(command.Key) };
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return Unconfirmed;
        }
    }

    private static async Task ReceiveMutationAsync(HttpContext context)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (request.ContentLength is not (> 0 and <= 2 * HostingLimits.MaxPackageBytes))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        AppMutation? command;
        try
        {
            command = await JsonSerializer.DeserializeAsync<AppMutation>(request.Body, HostingJson.Options, ct);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (command is not { Valid: true })
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var apps = context.RequestServices.GetRequiredService<AppService>();
        var result = await command.ApplyAsync(apps, ct);
        var response = result switch
        {
            HostedAppInfo app => Results.Json(app, HostingJson.Options),
            InvokeAppResponse invoked => Results.Json(invoked, HostingJson.Options),
            DeletedAppResponse deleted => Results.Json(deleted, HostingJson.Options),
            HostingError error => Results.Json(error, HostingJson.Options, statusCode: error.Status),
        };
        await response.ExecuteAsync(context);
    }
}
