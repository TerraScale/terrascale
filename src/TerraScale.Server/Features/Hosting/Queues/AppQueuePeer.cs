using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Background;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Queues;

public sealed record AppQueueForward(AppKey App, string Version, string DatabaseId, string Binding, AppQueueCall Call);

public sealed class AppQueuePeer(QueueAuthority authority, PeerDiscovery discovery, ReplicationConfig config) : IDisposable
{
    internal const string Path = "internal/hosting/queue";
    private readonly HttpClient _http = InternalPeerHttpFactory.CreateClient(connectTimeout: TimeSpan.FromSeconds(2));

    internal async ValueTask<AppQueueReply> ForwardAsync(AppInvocation invocation, AppDataTarget target, AppQueueCall call, CancellationToken ct)
    {
        var owner = await authority.OwnerAfterHandoverAsync(target.Database, ct).ConfigureAwait(false);
        if (owner is null || owner == config.NodeId || discovery.Find(owner) is not { } peer) { return AppQueueReply.Unavailable(); }
        var forward = new AppQueueForward(invocation.Key, invocation.Version, target.Database.Id, target.BindingName, call);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url}/{Path}", UriKind.Absolute));
            request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, config.PeerSecretValue);
            request.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, config.NodeId);
            request.Content = JsonContent.Create(forward, options: ServerJson.Options);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) { return AppQueueReply.Unavailable(); }
            return await response.Content.ReadFromJsonAsync<AppQueueReply>(ServerJson.Options, ct).ConfigureAwait(false) ?? AppQueueReply.Unavailable();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            return AppQueueReply.Unavailable();
        }
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class ForwardAppQueueEndpoint(PeerAuth auth, TimeProvider time, AppQueueReceiver? receiver = null)
    : Endpoint<AppQueueForward, IResult>
{
    public override void Configure()
    {
        Post("/" + AppQueuePeer.Path);
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Tags("Hosting");
    }

    public override async ValueTask<IResult> HandleAsync(AppQueueForward request, CancellationToken cancellationToken)
    {
        if (auth.Verify(HttpContext) is not PeerAuthorized) { return Results.Unauthorized(); }
        if (receiver is null) { return Results.StatusCode(503); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var result = await receiver.ServeAsync(request, linked.Token).ConfigureAwait(false);
        return Results.Json(result, ServerJson.Options);
    }

}

internal sealed class AppQueueReceiver(AppServingGate gate, AppReleaseStore releases,
    AppTenants tenants, AppTenancyGate tenancy, AppDataTargets targets, QueueAuthority authority,
    AppNativeQueues queues, FleetKeyAccess fleet, ReplicationCoordinator replication, TimeProvider time)
{
    internal async ValueTask<AppQueueReply> ServeAsync(AppQueueForward request, CancellationToken ct)
    {
        var call = request.Call;
        if (fleet.Level < KeyAccessLevels.QueueLabels || call is null || call.Tenant is null
            || !AppQueueFormat.IsValidTenant(call.Tenant) || !AppQueueFormat.IsValidQueueName(call.Queue)
            || call.Op is not ("send" or "receive" or "ack" or "retry" or "extend" or "deadLetter")
            || await gate.CheckAppAsync(request.App, ct).ConfigureAwait(false) != AppServing.Allowed
            || await releases.GetAsync(request.App, ct).ConfigureAwait(false) is not AppReleaseAppRecord record
            || record.Releases.FirstOrDefault(r => r.Version == request.Version) is not { NeedsRedeploy: false, Manifest: { } json }
            || AppManifestReader.Read(json, BackgroundAppSource.PermissiveLimits) is not AppManifest manifest)
        {
            return AppQueueReply.Unavailable();
        }
        var declared = manifest.Queues.FirstOrDefault(q => q.Name == call.Queue);
        if (declared is not null && declared.Database != request.Binding)
        {
            return new AppQueueReply(HostFailure.Forbidden("Queue binding mismatch."));
        }
        AppTenant? tenant = null;
        if (call.Tenant.Length > 0)
        {
            if (await tenants.FromIdAsync(request.App.ProjectId, call.Tenant, ct).ConfigureAwait(false) is not AppTenant resolved)
            {
                return new AppQueueReply(HostFailure.Forbidden("An active tenant is required."));
            }
            tenant = resolved;
        }
        if (await tenancy.CheckAsync(request.App, manifest, tenant, ct).ConfigureAwait(false) is not AppTenancyAllowed)
        {
            return new AppQueueReply(HostFailure.Forbidden("The tenant cannot access this app."));
        }
        var invocation = new AppInvocation(request.App, request.Version, manifest, AppTrigger.Http, null, tenant, time.GetUtcNow().AddSeconds(5));
        if (await targets.ResolveAsync(invocation, request.Binding, true, ct).ConfigureAwait(false) is not AppDataTarget target
            || target.Database.Id != request.DatabaseId || target.Database.ProjectId != request.App.ProjectId
            || !await authority.IsLocalAsync(target.Database, ct).ConfigureAwait(false))
        {
            return AppQueueReply.Unavailable();
        }
        var slot = replication.BeginCommitScope();
        var reply = await queues.LocalAsync(target, call with { Attempts = declared?.MaxAttempts }, ct).ConfigureAwait(false);
        return reply with { Bookmark = slot.Resolve(target.EngineKey)?.Format() };
    }
}
