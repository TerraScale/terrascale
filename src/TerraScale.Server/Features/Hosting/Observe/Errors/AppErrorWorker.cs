using System.Text;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Metrics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorWorker(
    AppErrorConfig config,
    ErrorSink sink,
    AppErrorStore localStore,
    AppErrorIssueStore issueStore,
    AppErrorAlertRuleStore alertRuleStore,
    AppErrorCluster cluster,
    AppErrorAlertEvaluator alertEvaluator,
    PeerDiscovery discovery,
    TimeProvider timeProvider,
    ILogger<AppErrorWorker> logger,
    AppLogStream? logStream = null,
    IAppErrorSymbolicator? symbolicator = null,
    AppErrorSymbolicationService? symbolication = null) : BackgroundService
{
    private const int MaxSamplesPerBatch = 256;
    private const int MaxUnsymbolicatedScan = 16;
    private long _nextPruneAt;
    private long _nextAlertAt;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await FlushNowAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex.Message);
        }
    }

    public async ValueTask FlushNowAsync(CancellationToken cancellationToken)
    {
        await issueStore.ProcessPendingCleanupsAsync(cancellationToken).ConfigureAwait(false);

        var samples = DrainSamples();
        var deltas = sink.DrainDeltas();
        if (deltas.Count == 0 && samples.Count == 0)
        {
            return;
        }

        var resolutions = await ResolveCanonicalMapAsync(deltas, samples, cancellationToken).ConfigureAwait(false);

        var storedEvents = new List<StoredErrorEvent>(samples.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            resolutions.TryGetValue((sample.Capture.Key.Id, sample.Fingerprint), out var res);
            storedEvents.Add(BuildStoredEvent(sample, res));
        }

        var coalesced = CoalesceDeltas(deltas, resolutions);
        var flushed = await localStore.FlushAsync(coalesced.Deltas, storedEvents, cancellationToken).ConfigureAwait(false);
        if (flushed is AppErrorStorageFailure failure)
        {
            sink.RestoreDeltas(deltas);
            LogFlushFailed(logger, failure.Message);
            return;
        }

        for (var i = 0; i < coalesced.Deltas.Count; i++)
        {
            var delta = coalesced.Deltas[i];
            var symFp = coalesced.SymbolFingerprints[i];
            var localTotal = await ReadLocalTotalAsync(delta.Key, delta.Fingerprint, delta.Count, cancellationToken).ConfigureAwait(false);
            switch (await issueStore.SyncObservedAsync(delta, localTotal, cancellationToken, symFp).ConfigureAwait(false))
            {
                case AppErrorIssueRecord:
                    break;
                case AppErrorStorageFailure syncFailure:
                    LogSyncFailed(logger, delta.Key.Name, syncFailure.Message);
                    break;
            }
        }
    }

    public async ValueTask EvaluateAlertsNowAsync(CancellationToken cancellationToken)
    {
        var enabledRules = await alertRuleStore.ListEnabledAsync(cancellationToken).ConfigureAwait(false);
        if (enabledRules.Count == 0)
        {
            return;
        }

        var peerNodes = BuildPeerNodes();
        for (var i = 0; i < enabledRules.Count; i++)
        {
            var rule = enabledRules[i];
            if (!rule.Enabled)
            {
                continue;
            }

            var key = new AppKey(rule.ProjectId, rule.App);
            if (!AppAlertOwnership.IsOwner(key.Id, config.Node, peerNodes))
            {
                continue;
            }

            try
            {
                var (recent, baseline, baselineHours) = rule.SpikeEnabled
                    ? await cluster.ReadClusterSpikeAsync(key, rule.SpikeWindowMinutes, cancellationToken).ConfigureAwait(false)
                    : (0L, 0L, 1L);
                await alertEvaluator.EvaluateAsync(key, rule, recent, baseline, baselineHours, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogAlertFailed(logger, key.Name, ex.Message);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        _nextPruneAt = now + (long)config.PruneInterval.TotalSeconds;
        _nextAlertAt = now + (long)config.AlertInterval.TotalSeconds;

        using var timer = new PeriodicTimer(config.FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunTickAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunTickAsync(CancellationToken cancellationToken)
    {
        await FlushNowAsync(cancellationToken).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (now >= _nextPruneAt)
        {
            _nextPruneAt = now + (long)config.PruneInterval.TotalSeconds;
            switch (await localStore.PruneAsync(cancellationToken).ConfigureAwait(false))
            {
                case AppErrorFlushed:
                    break;
                case AppErrorStorageFailure failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

            await localStore.MigrateLegacyRowsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (now >= _nextAlertAt)
        {
            _nextAlertAt = now + (long)config.AlertInterval.TotalSeconds;
            await EvaluateAlertsNowAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private List<QueuedErrorSample> DrainSamples()
    {
        var batch = new List<QueuedErrorSample>();
        var reader = sink.SampleReader;
        while (batch.Count < MaxSamplesPerBatch && reader.TryRead(out var sample))
        {
            batch.Add(sample);
        }

        return batch;
    }

    private async ValueTask<Dictionary<(string AppId, string RawFp), CanonicalResolution>> ResolveCanonicalMapAsync(
        IReadOnlyList<AppErrorIssueDelta> deltas,
        List<QueuedErrorSample> samples,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<(string AppId, string RawFp), CanonicalResolution>();
        var sampleByKey = new Dictionary<(string AppId, string RawFp), QueuedErrorSample>();
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            sampleByKey.TryAdd((s.Capture.Key.Id, s.Fingerprint), s);
        }

        var seenKeys = new HashSet<(string AppId, string RawFp)>();
        var candidates = new List<(AppKey Key, string RawFp)>(deltas.Count + samples.Count);
        for (var i = 0; i < deltas.Count; i++)
        {
            var pair = (deltas[i].Key.Id, deltas[i].Fingerprint);
            if (seenKeys.Add(pair))
            {
                candidates.Add((deltas[i].Key, deltas[i].Fingerprint));
            }
        }

        for (var i = 0; i < samples.Count; i++)
        {
            var pair = (samples[i].Capture.Key.Id, samples[i].Fingerprint);
            if (seenKeys.Add(pair))
            {
                candidates.Add((samples[i].Capture.Key, samples[i].Fingerprint));
            }
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var (key, rawFp) = candidates[i];
            var mapKey = (key.Id, rawFp);

            if (sink.TryResolveAlias(key, rawFp, out var memAlias))
            {
                map[mapKey] = new CanonicalResolution(memAlias, null, null, null, null);
                continue;
            }

            var storedAlias = await localStore.TryResolveAliasAsync(key, rawFp, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(storedAlias) && !string.Equals(storedAlias, rawFp, StringComparison.Ordinal))
            {
                sink.RegisterAlias(key, rawFp, storedAlias);
                map[mapKey] = new CanonicalResolution(storedAlias, null, null, null, null);
                continue;
            }

            if (symbolication is null || !symbolication.IsEnabled)
            {
                continue;
            }

            if (!sampleByKey.TryGetValue(mapKey, out var sample)
                || sample.Capture.Fingerprint is { Count: > 0 })
            {
                continue;
            }

            var rawStack = ResolveSampleStack(sample.Capture);
            if (string.IsNullOrWhiteSpace(rawStack))
            {
                continue;
            }

            var existingByRawOutcome = await issueStore.GetAsync(key, rawFp, cancellationToken).ConfigureAwait(false);
            var existingByRaw = existingByRawOutcome is AppErrorIssueRecord rawRec ? rawRec : null;
            if (existingByRaw is not null && !string.IsNullOrEmpty(existingByRaw.SymbolFingerprint))
            {
                continue;
            }

            var scrubbedStack = ErrorScrubber.SanitizeMultiline(rawStack, ErrorScrubber.MaxStackBytes);
            var rawFrames = ErrorStackParser.Parse(scrubbedStack, sample.Capture.Source);
            var release = string.IsNullOrWhiteSpace(sample.Capture.Version)
                ? "unknown"
                : ErrorScrubber.SanitizeLine(sample.Capture.Version.Trim(), ErrorScrubber.MaxReleaseBytes);

            var sym = await symbolication.SymbolicateStackAsync(
                key, release, scrubbedStack, rawFrames, sample.Capture.Source, cancellationToken).ConfigureAwait(false);
            if (!sym.AnySymbolicated)
            {
                continue;
            }

            var symGroup = ErrorGrouping.ComputeFromFrames(
                sample.Capture.Trigger,
                sample.Capture.Type,
                sample.Capture.Message,
                sym.Frames,
                sample.Capture.Method,
                sample.Capture.RoutePath,
                sample.Capture.Status,
                sample.Capture.ErrorCode);

            var existingBySym = await issueStore.FindBySymbolFingerprintAsync(key, symGroup.Fingerprint, cancellationToken).ConfigureAwait(false);
            if (existingBySym is not null)
            {
                var canonical = existingBySym.Fingerprint;
                if (!string.Equals(rawFp, canonical, StringComparison.Ordinal))
                {
                    await localStore.SaveAliasAsync(key, rawFp, canonical, cancellationToken).ConfigureAwait(false);
                    if (existingByRaw is not null)
                    {
                        await localStore.MergeIssueLocalAsync(key, rawFp, canonical, cancellationToken).ConfigureAwait(false);
                        await issueStore.DeleteAsync(key, rawFp, cancellationToken).ConfigureAwait(false);
                    }
                }

                map[mapKey] = new CanonicalResolution(canonical, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, sym.Frames);
                continue;
            }

            if (existingByRaw is not null)
            {
                var canonical = existingByRaw.Fingerprint;
                if (!string.Equals(symGroup.Fingerprint, canonical, StringComparison.Ordinal))
                {
                    await localStore.SaveAliasAsync(key, symGroup.Fingerprint, canonical, cancellationToken).ConfigureAwait(false);
                }

                map[mapKey] = new CanonicalResolution(canonical, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, sym.Frames);
                continue;
            }

            var matchedOlder = await TryMatchUnsymbolicatedIssueAsync(key, symGroup.Fingerprint, cancellationToken).ConfigureAwait(false);
            if (matchedOlder is not null)
            {
                var canonical = matchedOlder.Fingerprint;
                await issueStore.UpgradeSymbolInfoAsync(key, canonical, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, cancellationToken).ConfigureAwait(false);
                await localStore.SaveAliasAsync(key, rawFp, canonical, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(symGroup.Fingerprint, canonical, StringComparison.Ordinal))
                {
                    await localStore.SaveAliasAsync(key, symGroup.Fingerprint, canonical, cancellationToken).ConfigureAwait(false);
                }

                map[mapKey] = new CanonicalResolution(canonical, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, sym.Frames);
                continue;
            }

            var freshCanonical = symGroup.Fingerprint;
            if (!string.Equals(rawFp, freshCanonical, StringComparison.Ordinal))
            {
                await localStore.SaveAliasAsync(key, rawFp, freshCanonical, cancellationToken).ConfigureAwait(false);
            }

            map[mapKey] = new CanonicalResolution(freshCanonical, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, sym.Frames);
        }

        return map;
    }

    private async ValueTask<AppErrorIssueRecord?> TryMatchUnsymbolicatedIssueAsync(
        AppKey key, string targetSymbolFingerprint, CancellationToken cancellationToken)
    {
        if (symbolication is null || !symbolication.IsEnabled)
        {
            return null;
        }

        var existing = await issueStore.ListByAppAsync(key, cancellationToken).ConfigureAwait(false);
        var checkedCount = 0;
        for (var i = 0; i < existing.Count && checkedCount < MaxUnsymbolicatedScan; i++)
        {
            var rec = existing[i];
            if (!string.IsNullOrEmpty(rec.SymbolFingerprint))
            {
                continue;
            }

            checkedCount++;
            var latest = await localStore.ReadLatestEventAsync(key, rec.Fingerprint, cancellationToken).ConfigureAwait(false);
            if (latest is null || string.IsNullOrWhiteSpace(latest.Stack))
            {
                continue;
            }

            var sym = await symbolication.SymbolicateStackAsync(
                key,
                latest.Release,
                latest.Stack,
                latest.Frames,
                ErrorLabels.ParseSource(latest.Source),
                cancellationToken).ConfigureAwait(false);
            if (!sym.AnySymbolicated)
            {
                continue;
            }

            var group = ErrorGrouping.ComputeFromFrames(
                ParseTrigger(latest.Trigger),
                latest.Type,
                latest.Message,
                sym.Frames,
                latest.Method,
                latest.RoutePath,
                latest.Status,
                latest.ErrorCode);
            if (string.Equals(group.Fingerprint, targetSymbolFingerprint, StringComparison.Ordinal))
            {
                return rec;
            }
        }

        return null;
    }

    private static (List<AppErrorIssueDelta> Deltas, List<string?> SymbolFingerprints) CoalesceDeltas(
        IReadOnlyList<AppErrorIssueDelta> deltas,
        Dictionary<(string AppId, string RawFp), CanonicalResolution> resolutions)
    {
        var indexMap = new Dictionary<(string AppId, string CanonicalFp), int>(deltas.Count);
        var merged = new List<AppErrorIssueDelta>(deltas.Count);
        var symFps = new List<string?>(deltas.Count);

        for (var i = 0; i < deltas.Count; i++)
        {
            var d = deltas[i];
            var canonicalFp = d.Fingerprint;
            string? symFp = null;
            if (resolutions.TryGetValue((d.Key.Id, d.Fingerprint), out var res))
            {
                canonicalFp = res.CanonicalFingerprint;
                symFp = res.SymbolFingerprint;
                d = d with
                {
                    Fingerprint = canonicalFp,
                    Title = string.IsNullOrEmpty(res.Title) ? d.Title : res.Title,
                    Culprit = string.IsNullOrEmpty(res.Culprit) ? d.Culprit : res.Culprit,
                };
            }

            var key = (d.Key.Id, canonicalFp);
            if (!indexMap.TryGetValue(key, out var idx))
            {
                indexMap[key] = merged.Count;
                merged.Add(d);
                symFps.Add(symFp);
            }
            else
            {
                merged[idx] = CombineDeltas(merged[idx], d);
                symFps[idx] ??= symFp;
            }
        }

        return (merged, symFps);
    }

    private static AppErrorIssueDelta CombineDeltas(in AppErrorIssueDelta a, in AppErrorIssueDelta b)
    {
        var releases = new List<string>(a.Releases.Count + b.Releases.Count);
        var seenRel = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < a.Releases.Count; i++)
        {
            if (seenRel.Add(a.Releases[i]))
            {
                releases.Add(a.Releases[i]);
            }
        }

        for (var i = 0; i < b.Releases.Count && releases.Count < 32; i++)
        {
            if (seenRel.Add(b.Releases[i]))
            {
                releases.Add(b.Releases[i]);
            }
        }

        var mins = new Dictionary<long, long>(a.MinuteCounts);
        foreach (var (ep, cnt) in b.MinuteCounts)
        {
            mins[ep] = mins.GetValueOrDefault(ep) + cnt;
        }

        var hrs = new Dictionary<long, long>(a.HourCounts);
        foreach (var (ep, cnt) in b.HourCounts)
        {
            hrs[ep] = hrs.GetValueOrDefault(ep) + cnt;
        }

        var bIsNewer = b.LastSeenMs >= a.LastSeenMs;
        return new AppErrorIssueDelta(
            Key: a.Key,
            Fingerprint: a.Fingerprint,
            Count: a.Count + b.Count,
            DroppedCount: a.DroppedCount + b.DroppedCount,
            FirstSeenMs: Math.Min(a.FirstSeenMs, b.FirstSeenMs),
            LastSeenMs: Math.Max(a.LastSeenMs, b.LastSeenMs),
            FirstRelease: a.FirstSeenMs <= b.FirstSeenMs ? a.FirstRelease : b.FirstRelease,
            LastRelease: bIsNewer ? b.LastRelease : a.LastRelease,
            Releases: releases,
            Type: bIsNewer ? b.Type : a.Type,
            Title: bIsNewer ? b.Title : a.Title,
            Culprit: bIsNewer ? b.Culprit : a.Culprit,
            Level: bIsNewer ? b.Level : a.Level,
            Source: bIsNewer ? b.Source : a.Source,
            UserSketch: ErrorDistinctSketch.MergeEncoded(a.UserSketch, b.UserSketch),
            TenantSketch: ErrorDistinctSketch.MergeEncoded(a.TenantSketch, b.TenantSketch),
            MinuteCounts: mins,
            HourCounts: hrs);
    }

    private string? ResolveSampleStack(ErrorCapture cap)
    {
        var hasStack = !string.IsNullOrWhiteSpace(cap.Stack);
        if (logStream is null || string.IsNullOrWhiteSpace(cap.InvocationId)
            || (hasStack && !cap.Stack!.Contains("wasm backtrace:", StringComparison.Ordinal)))
        {
            return cap.Stack;
        }

        var read = logStream.Read(cap.Key, Math.Min(200, logStream.Limits.MaxEntriesPerApp), kind: AppLogKind.Guest);
        if (read is not AppLogStreamPage page || page.Items.Count == 0)
        {
            return cap.Stack;
        }

        StringBuilder? fatal = null;
        foreach (var item in page.Items)
        {
            if (item is not AppGuestLogEntry guest || guest.Level != AppLogLevel.Error
                || guest.InvocationId != cap.InvocationId || guest.Version != cap.Version || guest.TenantId != cap.TenantId)
            {
                continue;
            }

            if (guest.Message.StartsWith("fatal error: out of memory", StringComparison.Ordinal))
            {
                fatal = new StringBuilder();
            }

            if (fatal is null)
            {
                continue;
            }

            if (fatal.Length > 0 && guest.Message.StartsWith("goroutine ", StringComparison.Ordinal))
            {
                break;
            }

            if (fatal.Length == 0 && !guest.Message.StartsWith("goroutine ", StringComparison.Ordinal))
            {
                continue;
            }

            if (fatal.Length + guest.Message.Length >= ErrorScrubber.MaxStackBytes / 2)
            {
                break;
            }

            fatal.AppendLine(guest.Message.StartsWith(@"\t", StringComparison.Ordinal) ? guest.Message[2..] : guest.Message);
        }

        if (fatal is { Length: > 0 } && fatal.ToString().Contains(".go:", StringComparison.Ordinal))
        {
            return fatal.Append(cap.Stack).ToString();
        }

        if (hasStack)
        {
            return cap.Stack;
        }

        for (var i = page.Items.Count - 1; i >= 0; i--)
        {
            if (page.Items[i] is AppGuestLogEntry guest
                && guest.Level == AppLogLevel.Error
                && string.Equals(guest.InvocationId, cap.InvocationId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(guest.Message))
            {
                return guest.Message;
            }
        }

        return null;
    }

    private StoredErrorEvent BuildStoredEvent(QueuedErrorSample sample, CanonicalResolution? resolution)
    {
        var cap = sample.Capture;
        var rawStack = ResolveSampleStack(cap);
        var scrubbedStack = string.IsNullOrEmpty(rawStack)
            ? null
            : ErrorScrubber.SanitizeMultiline(rawStack, ErrorScrubber.MaxStackBytes);
        var frames = resolution?.Frames ?? ErrorStackParser.Parse(scrubbedStack, cap.Source);
        if (resolution?.Frames is null && symbolicator is not null && frames.Count > 0)
        {
            try
            {
                frames = symbolicator.Symbolicate(cap.Key, cap.Version, frames);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSymbolicateFailed(logger, cap.Key.Name, ex.Message);
            }
        }

        var logs = cap.Logs is { Count: > 0 }
            ? ErrorScrubber.ScrubLogs(cap.Logs)
            : ExtractInvocationLogs(cap.Key, cap.InvocationId);

        var hostCalls = cap.HostCalls is { Count: > 0 }
            ? ErrorScrubber.ScrubHostCalls(cap.HostCalls)
            : ErrorScrubber.SnapshotTraceCalls(cap.Trace);

        var tags = ErrorScrubber.ScrubMap(cap.Tags);
        var extra = ErrorScrubber.ScrubMap(cap.Extra);
        var payload = new AppErrorStore.StoredEventPayload(scrubbedStack, frames, logs, hostCalls, tags, extra);
        var payloadJson = JsonSerializer.Serialize(payload, ServerJson.Options);

        var release = string.IsNullOrWhiteSpace(cap.Version)
            ? "unknown"
            : ErrorScrubber.SanitizeLine(cap.Version.Trim(), ErrorScrubber.MaxReleaseBytes);
        var message = ErrorScrubber.SanitizeLine(cap.Message, ErrorScrubber.MaxMessageBytes);
        var method = ErrorScrubber.SanitizeMethod(cap.Method);
        var routePath = ErrorScrubber.NormalizeRoutePath(cap.RoutePath);
        var errorCode = string.IsNullOrWhiteSpace(cap.ErrorCode) ? null : ErrorScrubber.SanitizeToken(cap.ErrorCode, "error");
        var tenantId = string.IsNullOrWhiteSpace(cap.TenantId) ? null : ErrorScrubber.SanitizeId(cap.TenantId, 64);
        var userHash = ErrorScrubber.HashUserId(config.UserHashKey, cap.Key, cap.UserId);
        var requestId = string.IsNullOrWhiteSpace(cap.RequestId) ? null : ErrorScrubber.SanitizeId(cap.RequestId, 64);
        var traceId = string.IsNullOrWhiteSpace(cap.TraceId) ? null : ErrorScrubber.SanitizeId(cap.TraceId, 64);
        var status = cap.Status is >= 100 and <= 599 ? cap.Status : null;
        var canonicalFp = resolution?.CanonicalFingerprint ?? sample.Fingerprint;

        var sizeBytes = Encoding.UTF8.GetByteCount(payloadJson)
            + Encoding.UTF8.GetByteCount(message)
            + Encoding.UTF8.GetByteCount(routePath)
            + 256;

        return new StoredErrorEvent(
            EventId: sample.EventId,
            Key: cap.Key,
            Fingerprint: canonicalFp,
            OccurredAtMs: sample.OccurredAtMs,
            Release: release,
            Trigger: ErrorLabels.Trigger(cap.Trigger),
            Source: ErrorLabels.Source(cap.Source),
            Level: ErrorLabels.Level(cap.Level),
            Type: sample.NormalizedType,
            Message: message,
            Method: method,
            RoutePath: routePath,
            Status: status,
            ErrorCode: errorCode,
            TenantId: tenantId,
            UserHash: userHash,
            RequestId: requestId,
            TraceId: traceId,
            Stack: scrubbedStack,
            Frames: frames,
            Logs: logs,
            HostCalls: hostCalls,
            Tags: tags,
            Extra: extra,
            PayloadJson: payloadJson,
            SizeBytes: sizeBytes);
    }

    internal static AppTrigger ParseTrigger(string? raw) => raw switch
    {
        "upload" => AppTrigger.Upload,
        "live" => AppTrigger.Live,
        "proxy" => AppTrigger.Proxy,
        "socket" => AppTrigger.Socket,
        "cron" => AppTrigger.Cron,
        "queue" => AppTrigger.Queue,
        "job" => AppTrigger.Job,
        "payment" => AppTrigger.Payment,
        "preflight" => AppTrigger.Preflight,
        "app_call" => AppTrigger.AppCall,
        "describe" => AppTrigger.Describe,
        _ => AppTrigger.Http,
    };

    private sealed record CanonicalResolution(
        string CanonicalFingerprint,
        string? SymbolFingerprint,
        string? Title,
        string? Culprit,
        IReadOnlyList<ErrorStackFrame>? Frames);

    private IReadOnlyList<ErrorBreadcrumbLog> ExtractInvocationLogs(AppKey key, string? invocationId)
    {
        if (logStream is null || string.IsNullOrWhiteSpace(invocationId))
        {
            return [];
        }

        var read = logStream.Read(key, Math.Min(200, logStream.Limits.MaxEntriesPerApp), kind: AppLogKind.Guest);
        if (read is not AppLogStreamPage page || page.Items.Count == 0)
        {
            return [];
        }

        var matching = new List<ErrorBreadcrumbLog>(ErrorScrubber.MaxBreadcrumbLogs);
        for (var i = 0; i < page.Items.Count; i++)
        {
            if (page.Items[i] is AppGuestLogEntry guest
                && string.Equals(guest.InvocationId, invocationId, StringComparison.Ordinal))
            {
                var level = guest.Level switch
                {
                    AppLogLevel.Debug => "debug",
                    AppLogLevel.Warn => "warn",
                    AppLogLevel.Error => "error",
                    _ => "info",
                };
                matching.Add(new ErrorBreadcrumbLog(guest.At, level, guest.Message, guest.Fields));
            }
        }

        return matching.Count == 0 ? [] : ErrorScrubber.ScrubLogs(matching);
    }

    private async ValueTask<long> ReadLocalTotalAsync(AppKey key, string fingerprint, long fallbackCount, CancellationToken cancellationToken)
    {
        var window = new ErrorTrendWindow("24h", false, 0, ErrorTrendWindow.HourStep, ErrorTrendWindow.HourStep);
        var detail = await localStore.ReadLocalDetailAsync(key, fingerprint, window, 1, cancellationToken).ConfigureAwait(false);
        return detail is AppErrorLocalDetail found && found.Issue is { } summary ? summary.Count : fallbackCount;
    }

    private AppAlertPeerNode[] BuildPeerNodes()
    {
        var peers = discovery.GetPeers();
        if (peers.Count == 0)
        {
            return [];
        }

        var nodes = new AppAlertPeerNode[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            nodes[i] = new AppAlertPeerNode(peer.Node, discovery.IsReachable(peer.Node));
        }

        return nodes;
    }

    [LoggerMessage(EventId = 7491, Level = LogLevel.Warning, Message = "App errors flush failed: {Detail}")]
    private static partial void LogFlushFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7492, Level = LogLevel.Warning, Message = "App errors issue sync failed for {App}: {Detail}")]
    private static partial void LogSyncFailed(ILogger logger, string app, string detail);

    [LoggerMessage(EventId = 7493, Level = LogLevel.Warning, Message = "App errors prune failed: {Detail}")]
    private static partial void LogPruneFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7494, Level = LogLevel.Warning, Message = "App error alert evaluation failed for {App}: {Detail}")]
    private static partial void LogAlertFailed(ILogger logger, string app, string detail);

    [LoggerMessage(EventId = 7495, Level = LogLevel.Warning, Message = "App error symbolication failed for {App}: {Detail}")]
    private static partial void LogSymbolicateFailed(ILogger logger, string app, string detail);
}
