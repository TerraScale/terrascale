using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Hosting.Identity;
using TerraScale.Server.Features.Hosting.Rooms;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

internal sealed class AppLiveDirective(
    AppLiveHub hub,
    AppDataTargets targets,
    AppDataAccess dataAccess,
    AppTenancyGate tenancyGate,
    ReplicationCoordinator coordinator,
    IAppEdgeInvoker invoker,
    TimeProvider timeProvider) : IAppDirective
{
    public const string RequestStartTimestampKey = "TerraScale.AppEdge.RequestStartTimestamp";

    public string Kind => AppLiveDirectiveParser.Kind;

    public async ValueTask ExecuteAsync(
        AppEdgeRequest request,
        JsonElement directive,
        AppCallOutput output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);

        if (cancellationToken.IsCancellationRequested || request.Http.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var tenancyAllowed = await tenancyGate.CheckAsync(request.Key, request.Manifest, request.Tenant, cancellationToken).ConfigureAwait(false) switch
        {
            AppTenancyAllowed => true,
            AppTenantRequired or AppFeatureOff => false,
        };
        if (!tenancyAllowed)
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var parseOutcome = AppLiveDirectiveParser.ParseDirective(directive, hub.Options);
        var (spec, parseError) = parseOutcome switch
        {
            AppLiveSpec valid => (Spec: (AppLiveSpec?)valid, Error: (AppLiveInvalid?)null),
            AppLiveInvalid invalid => (null, invalid),
        };
        if (parseError is not null)
        {
            await WriteErrorAsync(request.Http, StatusCodes.Status502BadGateway, "invalid_live_directive", parseError.Reason, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? scopedRoom = null;
        if (spec!.Room is { Length: > 0 } rawRoom)
        {
            var roomOutcome = AppRoomScope.Resolve(request.Manifest, request.Tenant, rawRoom);
            var (resolvedRoom, roomError) = roomOutcome switch
            {
                ScopedRoom resolved => (Room: (string?)resolved.Room, Error: (ScopedRoomRejected?)null),
                ScopedRoomRejected rejected => (null, rejected),
            };
            if (roomError is { } rejectedRoom)
            {
                var status = string.Equals(rejectedRoom.Code, "forbidden", StringComparison.Ordinal)
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status502BadGateway;
                await WriteErrorAsync(request.Http, status, rejectedRoom.Code, rejectedRoom.Message, cancellationToken).ConfigureAwait(false);
                return;
            }

            scopedRoom = resolvedRoom;
        }

        var targetsOutcome = await ResolveTargetsAsync(request, spec, cancellationToken).ConfigureAwait(false);
        var (watchTargets, targetError) = targetsOutcome switch
        {
            IReadOnlyList<AppLiveWatchTarget> list => (Targets: (IReadOnlyList<AppLiveWatchTarget>?)list, Error: (HostFailure?)null),
            HostFailure failure => (null, failure),
        };
        if (targetError is not null)
        {
            await WriteErrorAsync(request.Http, AppDataAccess.StatusCodeFor(targetError), targetError.Code, targetError.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        var scopedSpec = spec with { Room = scopedRoom, GuestRoom = spec.Room };
        var catchupSince = ComputeCatchupSince(request);
        var query = request.Http.Request.QueryString.HasValue ? request.Http.Request.QueryString.Value![1..] : string.Empty;
        var initialFullWire = AppLiveWire.EncodeInitial(scopedSpec.Signals, scopedSpec.Html, scopedSpec.Selector, out var initialSignalsWire, out var initialHtmlWire);

        using var sink = new AppLiveClientSink(
            request,
            invoker,
            tenancyGate,
            hub.Options,
            hub.Admission.Config,
            timeProvider,
            cancellationToken,
            hub.Admission.Stopping);

        var acquireOutcome = hub.AcquireClient(request, watchTargets!, sink);
        var (clientLease, capacityError) = acquireOutcome switch
        {
            AppLiveClientLease lease => (Lease: (AppLiveClientLease?)lease, Error: (RealtimeCapacityExceeded?)null),
            RealtimeCapacityExceeded capacity => (null, capacity),
        };
        if (capacityError is { } rejectedCapacity)
        {
            await WriteCapacityExceededAsync(request.Http, rejectedCapacity, cancellationToken).ConfigureAwait(false);
            return;
        }

        using (clientLease!)
        {
            AppLiveSharedGroup? sharedGroup = null;
            AppLiveRunner? unsharedRunner = null;
            AppLiveFrame? sharedLatest = null;
            var createdShared = false;

            try
            {
                if (scopedSpec.Share is not null)
                {
                    var joinedResult = hub.JoinShared(
                        request,
                        scopedSpec,
                        watchTargets!,
                        query,
                        initialFullWire,
                        initialSignalsWire,
                        initialHtmlWire,
                        invoker,
                        sink);
                    var (joined, joinCapacity, joinInvalid) = joinedResult switch
                    {
                        AppLiveSharedJoin ok => (Joined: (AppLiveSharedJoin?)ok, Cap: (RealtimeCapacityExceeded?)null, Inv: (AppLiveInvalid?)null),
                        RealtimeCapacityExceeded cap => (null, cap, null),
                        AppLiveInvalid inv => (null, null, inv),
                    };
                    if (joinCapacity is { } capErr)
                    {
                        await WriteCapacityExceededAsync(request.Http, capErr, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (joinInvalid is { } invErr)
                    {
                        await WriteErrorAsync(request.Http, StatusCodes.Status502BadGateway, "invalid_live_directive", invErr.Reason, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    sharedGroup = joined!.Value.Group;
                    createdShared = joined.Value.Created;
                    sharedLatest = joined.Value.LatestFrame;
                }
                else
                {
                    unsharedRunner = new AppLiveRunner(
                        request.Key,
                        scopedSpec.RenderExport,
                        request.User,
                        request.Tenant,
                        request.Path,
                        query,
                        request.Release.Release.Version,
                        request.Manifest.Limits.Concurrency,
                        scopedSpec.State,
                        initialFullWire,
                        initialSignalsWire,
                        initialHtmlWire,
                        invoker,
                        hub.WatchHub,
                        hub.Rooms,
                        hub.Limiter,
                        hub.Options,
                        frame => sink.TryEnqueue(frame),
                        sink.Terminate,
                        sink.Token)
                    {
                        Errors = request.Key.Preview is null ? hub.ErrorsFor(request.Manifest) : null,
                    };

                    var attachOutcome = unsharedRunner.Attach(watchTargets!, scopedSpec.Room, scopedSpec.GuestRoom);
                    var (attachCap, attachInv) = attachOutcome switch
                    {
                        AppLiveAttached => (Cap: (RealtimeCapacityExceeded?)null, Inv: (AppLiveInvalid?)null),
                        RealtimeCapacityExceeded cap => (cap, null),
                        AppLiveInvalid inv => (null, inv),
                    };
                    if (attachCap is { } capErr)
                    {
                        await WriteCapacityExceededAsync(request.Http, capErr, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (attachInv is { } invErr)
                    {
                        await WriteErrorAsync(request.Http, StatusCodes.Status502BadGateway, "invalid_live_directive", invErr.Reason, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }

                await StartSseStreamAsync(request.Http, sink.Token).ConfigureAwait(false);
                if (!await sink.WriteInitialAsync(initialFullWire, sink.Token).ConfigureAwait(false))
                {
                    return;
                }

                ScheduleCatchup(watchTargets!, initialFullWire, initialSignalsWire, initialHtmlWire, catchupSince, sharedGroup, createdShared, sharedLatest, unsharedRunner, sink);
                await sink.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                if (sharedGroup is not null)
                {
                    hub.LeaveShared(sharedGroup, sink);
                }

                unsharedRunner?.Dispose();
            }
        }
    }

    private readonly union WatchTargetsOutcome(IReadOnlyList<AppLiveWatchTarget>, HostFailure);

    private async ValueTask<WatchTargetsOutcome> ResolveTargetsAsync(
        AppEdgeRequest request,
        AppLiveSpec spec,
        CancellationToken cancellationToken)
    {
        if (spec.Watches.Count == 0)
        {
            return Array.Empty<AppLiveWatchTarget>();
        }

        var deadline = timeProvider.GetUtcNow().AddMilliseconds(Math.Max(1_000, request.Manifest.Limits.TimeoutMs));
        var invocation = new AppInvocation(
            request.Key,
            request.Release.Release.Version,
            request.Manifest,
            AppTrigger.Live,
            spec.Share is null ? request.User : null,
            request.Tenant,
            deadline);

        var resolved = new AppLiveWatchTarget[spec.Watches.Count];
        var checkedGates = new HashSet<string>(StringComparer.Ordinal);
        var byBinding = new Dictionary<string, AppDataTarget>(StringComparer.Ordinal);

        for (var i = 0; i < spec.Watches.Count; i++)
        {
            var watch = spec.Watches[i];
            if (!byBinding.TryGetValue(watch.Database, out var target))
            {
                var targetOutcome = await targets.ResolveAsync(invocation, watch.Database, write: false, cancellationToken).ConfigureAwait(false);
                var (resolvedTarget, targetFailure) = UnwrapTarget(targetOutcome);
                if (targetFailure is not null)
                {
                    return targetFailure;
                }

                target = resolvedTarget!;
                byBinding[watch.Database] = target;

                if (checkedGates.Add(target.EngineKey))
                {
                    var gateOutcome = await coordinator.PassReadGateAsync(target.EngineKey, cancellationToken).ConfigureAwait(false);
                    if (MapReadGate(gateOutcome) is { } gateFailure)
                    {
                        return gateFailure;
                    }
                }
            }

            var scopeOutcome = await dataAccess.ScopeWatchAsync(target, watch.Collection, watch.Where, cancellationToken).ConfigureAwait(false);
            var (scoped, scopeFailure) = UnwrapScopedFilter(scopeOutcome);
            if (scopeFailure is not null)
            {
                return scopeFailure;
            }

            resolved[i] = new AppLiveWatchTarget(watch.Database, target, watch.Collection, scoped!.Where, scoped.RowScope);
        }

        return resolved;
    }

    private static (AppDataTarget? Target, HostFailure? Failure) UnwrapTarget(AppDataTargetResult outcome) => outcome switch
    {
        AppDataTarget ok => (ok, null),
        HostFailure failure => (null, failure),
    };

    private static HostFailure? MapReadGate(ReadGateOutcome outcome) => outcome switch
    {
        GateOpen or GateStale => null,
        GateCatchingUp => HostFailure.Unavailable("This server is still catching up on this database. Retry shortly."),
        GateUnavailable => HostFailure.Unavailable("This database is temporarily unavailable on this server. Retry shortly."),
        GateMissing => HostFailure.Unavailable(ReplicationCoordinator.DataMissingMessage),
    };

    private static (AppScopedFilter? Filter, HostFailure? Failure) UnwrapScopedFilter(AppScopedFilterResult outcome) => outcome switch
    {
        AppScopedFilter ok => (ok, null),
        HostFailure failure => (null, failure),
    };

    private void ScheduleCatchup(
        IReadOnlyList<AppLiveWatchTarget> watchTargets,
        byte[] initialFullWire,
        byte[] initialSignalsWire,
        byte[] initialHtmlWire,
        long catchupSince,
        AppLiveSharedGroup? sharedGroup,
        bool createdShared,
        AppLiveFrame? sharedLatest,
        AppLiveRunner? unsharedRunner,
        AppLiveClientSink sink)
    {
        var hasInitialPaint = initialFullWire.Length > 0;
        List<AppLiveChangeItem>? recentChanges = null;
        var opaque = false;

        for (var i = 0; i < watchTargets.Count; i++)
        {
            var target = watchTargets[i];
            var found = hub.WatchHub.ReadRecentChanges(
                target.Target.EngineKey,
                target.Collection,
                target.BindingName,
                catchupSince,
                target.RowScope,
                target.Where,
                out var topicOpaque);
            if (topicOpaque)
            {
                opaque = true;
            }

            if (found is { Count: > 0 })
            {
                (recentChanges ??= []).AddRange(found);
            }
        }

        var hasRecent = opaque || recentChanges is { Count: > 0 };
        if (sharedGroup is not null)
        {
            if (createdShared)
            {
                if (!hasInitialPaint || hasRecent)
                {
                    sharedGroup.Runner.TriggerCatchup(recentChanges, opaque);
                }
            }
            else if (sharedLatest is { } latest && !latest.Bytes.IsEmpty)
            {
                if (!hasInitialPaint || (!latest.Bytes.Span.SequenceEqual(initialFullWire)
                    && !latest.Bytes.Span.SequenceEqual(initialHtmlWire)
                    && !latest.Bytes.Span.SequenceEqual(initialSignalsWire)))
                {
                    sink.TryEnqueue(latest);
                }
            }
            else if (!hasInitialPaint || hasRecent)
            {
                sharedGroup.Runner.TriggerCatchup(recentChanges, opaque);
            }

            return;
        }

        if (unsharedRunner is not null && (!hasInitialPaint || hasRecent))
        {
            unsharedRunner.TriggerCatchup(recentChanges, opaque);
        }
    }

    private long ComputeCatchupSince(AppEdgeRequest request)
    {
        if (request.Http.Items.TryGetValue(RequestStartTimestampKey, out var raw) && raw is long startedTicks)
        {
            return startedTicks;
        }

        var now = timeProvider.GetTimestamp();
        var windowTicks = (long)(hub.Options.CatchupWindow.TotalSeconds * timeProvider.TimestampFrequency);
        return now - windowTicks;
    }

    private static async ValueTask StartSseStreamAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-store, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        if (HttpProtocol.IsHttp11(context.Request.Protocol))
        {
            response.Headers.Connection = "keep-alive";
        }

        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask WriteCapacityExceededAsync(HttpContext context, RealtimeCapacityExceeded capacity, CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var retrySeconds = Math.Max(1, (int)Math.Ceiling(capacity.RetryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
        await WriteErrorAsync(
            context,
            StatusCodes.Status503ServiceUnavailable,
            "realtime_capacity_exceeded",
            $"Realtime subscriber limit of {capacity.MaxSubscribers} per {capacity.Scope} is exhausted.",
            cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            new { code, message, requestId = context.TraceIdentifier },
            ServerJson.Options,
            cancellationToken).ConfigureAwait(false);
    }
}
