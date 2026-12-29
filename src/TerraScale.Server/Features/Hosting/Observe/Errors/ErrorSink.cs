using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe;
using TerraScale.Server.Features.Hosting.Observe.Analytics;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed record QueuedErrorSample(
    string EventId,
    string Fingerprint,
    string NormalizedType,
    string Title,
    string Culprit,
    ErrorCapture Capture,
    long OccurredAtMs);

internal sealed partial class ErrorSink : IAppBrowserErrorSink, IAppTelemetryErrorSink, IDisposable
{
    private const int HotCacheSize = 4096;
    private const int HotCacheMask = HotCacheSize - 1;
    private const int MaxTrackedReleasesPerIssue = 32;
    private const int MaxFingerprintAliases = 4096;

    private readonly AppErrorConfig _config;
    private readonly TimeProvider _time;
    private readonly ulong _userSketchSeed;
    private readonly ulong _tenantSketchSeed;
    private readonly uint _bootPrefix;
    private readonly HotCacheEntry?[] _hotCache = new HotCacheEntry?[HotCacheSize];
    private readonly Lock _admission = new();
    private readonly Dictionary<AppKey, int> _appCounts = [];
    private readonly Dictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<AccumulatorKey, IssueAccumulator> _accumulators = new();
    private readonly ConcurrentDictionary<AccumulatorKey, string> _aliases = new();
    private readonly Channel<QueuedErrorSample> _sampleChannel;
    private readonly long _sampleWindowSeconds;

    private long _eventSequence;
    private long _totalCaptured;
    private long _totalSampled;
    private long _totalDroppedSamples;
    private long _totalDroppedOverflow;
    private int _disposed;

    public ErrorSink(AppErrorConfig config, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(time);
        _config = config;
        _time = time;
        _sampleWindowSeconds = Math.Max(1L, (long)config.SampleWindow.TotalSeconds);
        Span<byte> randomPrefix = stackalloc byte[4];
        RandomNumberGenerator.Fill(randomPrefix);
        _bootPrefix = BinaryPrimitives.ReadUInt32LittleEndian(randomPrefix);
        _userSketchSeed = config.UserHashKey.Length >= 8
            ? BinaryPrimitives.ReadUInt64LittleEndian(config.UserHashKey.AsSpan(0, 8))
            : 0x9E3779B97F4A7C15UL;
        _tenantSketchSeed = config.UserHashKey.Length >= 16
            ? BinaryPrimitives.ReadUInt64LittleEndian(config.UserHashKey.AsSpan(8, 8))
            : 0xBF58476D1CE4E5B9UL;
        _sampleChannel = Channel.CreateBounded<QueuedErrorSample>(new BoundedChannelOptions(Math.Max(64, config.SampleQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public ChannelReader<QueuedErrorSample> SampleReader => _sampleChannel.Reader;

    public long TotalCaptured => Interlocked.Read(ref _totalCaptured);

    public long TotalSampled => Interlocked.Read(ref _totalSampled);

    public long TotalDroppedSamples => Interlocked.Read(ref _totalDroppedSamples);

    public long TotalDroppedOverflow => Interlocked.Read(ref _totalDroppedOverflow);

    public int ActiveAccumulators => _accumulators.Count;

    public ErrorCaptureReceipt Capture(ErrorCapture input)
    {
        if (input is null || !input.ErrorsEnabled || Volatile.Read(ref _disposed) != 0)
        {
            return ErrorCaptureReceipt.Skipped;
        }

        if (input.Key is null || string.IsNullOrEmpty(input.Key.ProjectId) || string.IsNullOrEmpty(input.Key.Name))
        {
            return ErrorCaptureReceipt.Skipped;
        }

        try
        {
            return CaptureCore(input);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ErrorCaptureReceipt.Skipped;
        }
    }

    public void RecordBrowserError(AppBrowserError error)
    {
        if (error is null)
        {
            return;
        }

        var stack = error.Stack;
        if (string.IsNullOrWhiteSpace(stack) && !string.IsNullOrWhiteSpace(error.SourceFile))
        {
            stack = error.Line is { } l
                ? error.Column is { } c
                    ? $"at <anonymous> ({error.SourceFile}:{l}:{c})"
                    : $"at <anonymous> ({error.SourceFile}:{l})"
                : $"at <anonymous> ({error.SourceFile})";
        }

        var type = string.IsNullOrWhiteSpace(error.Type)
            ? (error.UnhandledRejection ? "UnhandledRejection" : "Error")
            : error.Type;

        Capture(new ErrorCapture(
            Key: error.Key,
            Version: error.Version,
            Trigger: AppTrigger.Http,
            Type: type,
            Message: error.Message ?? string.Empty,
            Stack: stack,
            Source: ErrorSource.Browser,
            Level: ErrorLevel.Error,
            Method: "GET",
            RoutePath: error.Path,
            TenantId: error.TenantId,
            OccurredAt: error.OccurredAt));
    }

    string IAppTelemetryErrorSink.Capture(AppCapturedError error) =>
        CaptureTelemetryError(
            error.Key,
            error.Version,
            error.Trigger,
            error.InvocationId,
            error.TraceId,
            error.TenantId,
            error.UserId,
            error.Type,
            error.Message,
            error.Stack,
            error.Level,
            error.Fingerprint,
            error.Tags,
            error.Extra,
            error.OccurredAt);

    public string CaptureTelemetryError(
        AppKey key,
        string version,
        AppTrigger trigger,
        string invocationId,
        string? traceId,
        string? tenantId,
        string? userId,
        string type,
        string message,
        string? stack,
        string level,
        IReadOnlyList<string>? fingerprint,
        IReadOnlyDictionary<string, string>? tags,
        IReadOnlyDictionary<string, string>? extra,
        DateTimeOffset occurredAt,
        bool errorsEnabled = true)
    {
        var receipt = Capture(new ErrorCapture(
            Key: key,
            Version: version,
            Trigger: trigger,
            Type: type,
            Message: message,
            Stack: stack,
            Source: ErrorSource.Telemetry,
            Level: ErrorLabels.ParseLevel(level),
            TenantId: tenantId,
            UserId: userId,
            TraceId: traceId,
            InvocationId: invocationId,
            Fingerprint: fingerprint,
            Tags: tags,
            Extra: extra,
            ErrorsEnabled: errorsEnabled,
            OccurredAt: occurredAt));
        return receipt.Accepted ? receipt.EventId : string.Empty;
    }

    public IReadOnlyList<AppErrorIssueDelta> DrainDeltas()
    {
        if (_accumulators.IsEmpty)
        {
            return [];
        }

        var result = new List<AppErrorIssueDelta>(Math.Min(_accumulators.Count, 256));
        foreach (var pair in _accumulators)
        {
            var delta = pair.Value.Drain();
            if (delta.HasValue)
            {
                result.Add(delta.Value);
            }
            else if (pair.Value.IsIdle(_time.GetUtcNow().ToUnixTimeSeconds()))
            {
                if (RemoveAccumulator(pair.Key, out var removed))
                {
                    removed.MarkEvicted();
                }
            }
        }

        return result;
    }

    private IssueAccumulator? GetAccumulator(AccumulatorKey key, AppKey owner)
    {
        lock (_admission)
        {
            if (_accumulators.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var limit = _config.MaxInflightIssues;
            var appCount = _appCounts.GetValueOrDefault(owner);
            var projectCount = _projectCounts.GetValueOrDefault(owner.ProjectId);
            if (_accumulators.Count >= limit || appCount >= Math.Max(1, limit / 8) || projectCount >= Math.Max(1, limit / 4))
            {
                return null;
            }

            var created = new IssueAccumulator(owner, key.Fingerprint);
            _appCounts[owner] = appCount + 1;
            _projectCounts[owner.ProjectId] = projectCount + 1;
            _accumulators[key] = created;
            return created;
        }
    }

    private bool RemoveAccumulator(AccumulatorKey key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IssueAccumulator? removed)
    {
        lock (_admission)
        {
            if (!_accumulators.TryRemove(key, out removed))
            {
                return false;
            }

            var owner = removed.Owner;
            if (--_appCounts[owner] == 0)
            {
                _appCounts.Remove(owner);
            }

            if (--_projectCounts[owner.ProjectId] == 0)
            {
                _projectCounts.Remove(owner.ProjectId);
            }

            return true;
        }
    }

    public void RestoreDeltas(IReadOnlyList<AppErrorIssueDelta> deltas)
    {
        for (var i = 0; i < deltas.Count; i++)
        {
            var d = deltas[i];
            var key = new AccumulatorKey(d.Key.Id, d.Fingerprint);
            GetAccumulator(key, d.Key)?.Restore(d);
        }
    }

    public IReadOnlyList<AppErrorIssueDelta> SnapshotLive(AppKey key, string? fingerprint = null)
    {
        if (_accumulators.IsEmpty)
        {
            return [];
        }

        if (fingerprint is not null)
        {
            var accKey = new AccumulatorKey(key.Id, fingerprint);
            if (_accumulators.TryGetValue(accKey, out var single))
            {
                var snap = single.Snapshot();
                return snap.HasValue ? [snap.Value] : [];
            }

            return [];
        }

        var list = new List<AppErrorIssueDelta>();
        foreach (var pair in _accumulators)
        {
            if (string.Equals(pair.Key.AppId, key.Id, StringComparison.Ordinal))
            {
                var snap = pair.Value.Snapshot();
                if (snap.HasValue)
                {
                    list.Add(snap.Value);
                }
            }
        }

        return list;
    }

    public void RegisterAlias(AppKey key, string rawFingerprint, string canonicalFingerprint)
    {
        if (string.IsNullOrEmpty(rawFingerprint)
            || string.IsNullOrEmpty(canonicalFingerprint)
            || string.Equals(rawFingerprint, canonicalFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        if (_aliases.Count >= MaxFingerprintAliases)
        {
            _aliases.Clear();
        }

        _aliases[new AccumulatorKey(key.Id, rawFingerprint)] = canonicalFingerprint;
    }

    public bool TryResolveAlias(AppKey key, string rawFingerprint, out string canonicalFingerprint)
    {
        if (!_aliases.IsEmpty && _aliases.TryGetValue(new AccumulatorKey(key.Id, rawFingerprint), out var found))
        {
            canonicalFingerprint = found;
            return true;
        }

        canonicalFingerprint = rawFingerprint;
        return false;
    }

    public void ClearIssue(AppKey key, string fingerprint)
    {
        if (RemoveAccumulator(new AccumulatorKey(key.Id, fingerprint), out var removed))
        {
            removed.MarkEvicted();
        }

        if (!_aliases.IsEmpty)
        {
            foreach (var pair in _aliases)
            {
                if (string.Equals(pair.Key.AppId, key.Id, StringComparison.Ordinal)
                    && (string.Equals(pair.Key.Fingerprint, fingerprint, StringComparison.Ordinal)
                        || string.Equals(pair.Value, fingerprint, StringComparison.Ordinal)))
                {
                    _aliases.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    public void ClearApp(AppKey key)
    {
        foreach (var pair in _accumulators)
        {
            if (string.Equals(pair.Key.AppId, key.Id, StringComparison.Ordinal)
                && RemoveAccumulator(pair.Key, out var removed))
            {
                removed.MarkEvicted();
            }
        }

        if (!_aliases.IsEmpty)
        {
            foreach (var pair in _aliases)
            {
                if (string.Equals(pair.Key.AppId, key.Id, StringComparison.Ordinal))
                {
                    _aliases.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    public void ClearProject(string projectId)
    {
        var prefix = projectId + "_";
        foreach (var pair in _accumulators)
        {
            if (pair.Key.AppId.StartsWith(prefix, StringComparison.Ordinal)
                && RemoveAccumulator(pair.Key, out var removed))
            {
                removed.MarkEvicted();
            }
        }

        if (!_aliases.IsEmpty)
        {
            foreach (var pair in _aliases)
            {
                if (pair.Key.AppId.StartsWith(prefix, StringComparison.Ordinal))
                {
                    _aliases.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _sampleChannel.Writer.TryComplete();
        }
    }

    private ErrorCaptureReceipt CaptureCore(ErrorCapture input)
    {
        var now = input.OccurredAt ?? _time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var nowSec = now.ToUnixTimeSeconds();
        var release = NormalizeReleaseFast(input.Version);

        var resolved = ResolveGroupingFast(input);
        var fingerprint = resolved.Fingerprint;
        var aliased = _aliases.TryGetValue(new AccumulatorKey(input.Key.Id, fingerprint), out var alias);
        var acc = aliased ? null : resolved.Accumulator;
        if (acc is null || acc.IsEvicted)
        {
            fingerprint = alias ?? fingerprint;
            acc = GetAccumulator(new AccumulatorKey(input.Key.Id, fingerprint), input.Key);
            if (acc is null)
            {
                Interlocked.Increment(ref _totalDroppedOverflow);
                return ErrorCaptureReceipt.Skipped;
            }

            if (!aliased)
            {
                resolved.Accumulator = acc;
            }
        }

        var totalForIssue = acc.Record(
            nowMs,
            nowSec,
            release,
            resolved.NormalizedType,
            resolved.Title,
            resolved.Culprit,
            ErrorLabels.Level(input.Level),
            ErrorLabels.Source(input.Source),
            input.UserId is { Length: > 0 } u ? KeyedHash64(_userSketchSeed, input.Key.ProjectId, input.Key.Name, u) : null,
            input.TenantId is { Length: > 0 } t ? KeyedHash64(_tenantSketchSeed, input.Key.ProjectId, input.Key.Name, t) : null);

        Interlocked.Increment(ref _totalCaptured);

        var shouldSample = acc.ShouldSample(
            totalForIssue,
            nowSec / _sampleWindowSeconds,
            _config.InitialSamplesPerIssue,
            _config.SampleBurstPerWindow);

        var sampled = false;
        var eventId = string.Empty;
        if (shouldSample)
        {
            eventId = NextEventId();
            var queued = new QueuedErrorSample(
                eventId,
                fingerprint,
                resolved.NormalizedType,
                resolved.Title,
                resolved.Culprit,
                input,
                nowMs);
            if (_sampleChannel.Writer.TryWrite(queued))
            {
                sampled = true;
                Interlocked.Increment(ref _totalSampled);
            }
        }
        else if (input.Source == ErrorSource.Telemetry)
        {
            eventId = NextEventId();
        }

        if (!sampled)
        {
            acc.RecordDroppedSample();
            Interlocked.Increment(ref _totalDroppedSamples);
        }

        return new ErrorCaptureReceipt(eventId, fingerprint, Accepted: true, Sampled: sampled);
    }

    private HotCacheEntry ResolveGroupingFast(ErrorCapture input)
    {
        var hasCustomFp = input.Fingerprint is { Count: > 0 };
        var hasStack = !string.IsNullOrEmpty(input.Stack);
        var typeKey = input.Type ?? string.Empty;

        if (!hasCustomFp)
        {
            var isGenericType = IsGenericTypeForCache(typeKey);
            var messageKey = hasStack && !isGenericType ? string.Empty : (input.Message ?? string.Empty);
            var routeKey = hasStack ? string.Empty : (input.RoutePath ?? string.Empty);
            var methodKey = hasStack ? string.Empty : (input.Method ?? string.Empty);
            var stackKey = input.Stack ?? string.Empty;

            var hash = ComputeHotHash(input.Key.ProjectId, input.Key.Name, input.Trigger, input.Source, typeKey, messageKey, stackKey, methodKey, routeKey, input.ErrorCode);
            var slot = (int)(hash & HotCacheMask);
            var cached = Volatile.Read(ref _hotCache[slot]);
            if (cached is not null
                && cached.Hash == hash
                && cached.Trigger == input.Trigger
                && cached.Source == input.Source
                && FastEquals(cached.ProjectId, input.Key.ProjectId)
                && FastEquals(cached.AppName, input.Key.Name)
                && FastEquals(cached.RawType, typeKey)
                && FastEquals(cached.RawStack, stackKey)
                && FastEquals(cached.RawMessageKey, messageKey)
                && FastEquals(cached.RawRouteKey, routeKey)
                && FastEquals(cached.RawMethodKey, methodKey)
                && FastEquals(cached.RawErrorCode, input.ErrorCode))
            {
                return cached;
            }

            var computed = ErrorGrouping.Compute(
                input.Trigger, input.Source, input.Type, input.Message, input.Stack,
                input.Method, input.RoutePath, input.Status, input.ErrorCode, null);

            var entry = new HotCacheEntry(
                hash, input.Key.ProjectId, input.Key.Name, input.Trigger, input.Source, typeKey, stackKey,
                messageKey, routeKey, methodKey, input.ErrorCode,
                computed.Fingerprint, computed.NormalizedType, computed.Title, computed.Culprit);
            Volatile.Write(ref _hotCache[slot], entry);
            return entry;
        }

        var custom = ErrorGrouping.Compute(
            input.Trigger, input.Source, input.Type, input.Message, input.Stack,
            input.Method, input.RoutePath, input.Status, input.ErrorCode, input.Fingerprint);

        return new HotCacheEntry(
            0, input.Key.ProjectId, input.Key.Name, input.Trigger, input.Source, typeKey, string.Empty,
            string.Empty, string.Empty, string.Empty, input.ErrorCode,
            custom.Fingerprint, custom.NormalizedType, custom.Title, custom.Culprit);
    }

    private string NextEventId()
    {
        var seq = (ulong)Interlocked.Increment(ref _eventSequence);
        return string.Create(24, (_bootPrefix, seq), static (dest, state) =>
        {
            const string hex = "0123456789abcdef";
            var p = state._bootPrefix;
            for (var i = 7; i >= 0; i--)
            {
                dest[i] = hex[(int)(p & 0xF)];
                p >>= 4;
            }

            var s = state.seq;
            for (var i = 23; i >= 8; i--)
            {
                dest[i] = hex[(int)(s & 0xF)];
                s >>= 4;
            }
        });
    }

    private static bool IsGenericTypeForCache(string type) =>
        type.Length == 0
        || type.Equals("panic", StringComparison.OrdinalIgnoreCase)
        || type.Equals("Error", StringComparison.OrdinalIgnoreCase)
        || type.Equals("GuestTrap", StringComparison.OrdinalIgnoreCase)
        || type.Equals("trap", StringComparison.OrdinalIgnoreCase)
        || type.Equals("app_failed", StringComparison.OrdinalIgnoreCase)
        || type.Equals("RuntimeError", StringComparison.OrdinalIgnoreCase)
        || type.Equals("UnhandledRejection", StringComparison.OrdinalIgnoreCase);

    private static bool FastEquals(string? a, string? b) =>
        ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.Ordinal);

    private static string NormalizeReleaseFast(string? release)
    {
        if (string.IsNullOrEmpty(release))
        {
            return "unknown";
        }

        if (!char.IsWhiteSpace(release[0]) && !char.IsWhiteSpace(release[^1]) && release.Length <= ErrorScrubber.MaxReleaseBytes)
        {
            return release;
        }

        var trimmed = release.Trim();
        if (trimmed.Length == 0)
        {
            return "unknown";
        }

        return trimmed.Length <= ErrorScrubber.MaxReleaseBytes ? trimmed : trimmed[..ErrorScrubber.MaxReleaseBytes];
    }

    private static ulong KeyedHash64(ulong seed, string projectId, string appName, string value)
    {
        const ulong prime = 1099511628211UL;
        var hash = seed ^ 14695981039346656037UL;
        for (var i = 0; i < projectId.Length; i++)
        {
            hash ^= (byte)projectId[i];
            hash *= prime;
        }

        hash ^= (byte)'_';
        hash *= prime;
        for (var i = 0; i < appName.Length; i++)
        {
            hash ^= (byte)appName[i];
            hash *= prime;
        }

        hash ^= 0xFF;
        hash *= prime;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)(c & 0xFF);
            hash *= prime;
            if (c > 0xFF)
            {
                hash ^= (byte)(c >> 8);
                hash *= prime;
            }
        }

        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;
        return hash;
    }

    private static ulong ComputeHotHash(
        string projectId, string appName, AppTrigger trigger, ErrorSource source, string type,
        string message, string stack, string method, string route, string? errorCode)
    {
        const ulong prime = 1099511628211UL;
        var hash = 14695981039346656037UL;
        hash = Mix(hash, (ulong)trigger, prime);
        hash = Mix(hash, (ulong)source, prime);
        hash = MixStringSampled(hash, projectId, prime);
        hash = MixStringSampled(hash, appName, prime);
        hash = MixStringSampled(hash, type, prime);
        hash = MixStringSampled(hash, message, prime);
        hash = MixStringSampled(hash, stack, prime);
        hash = MixStringSampled(hash, method, prime);
        hash = MixStringSampled(hash, route, prime);
        if (errorCode is not null)
        {
            hash = MixStringSampled(hash, errorCode, prime);
        }

        return hash;
    }

    private static ulong Mix(ulong hash, ulong value, ulong prime) => (hash ^ value) * prime;

    private static ulong MixStringSampled(ulong hash, string s, ulong prime)
    {
        var len = s.Length;
        hash = (hash ^ (ulong)len) * prime;
        if (len <= 96)
        {
            for (var i = 0; i < len; i++)
            {
                hash = (hash ^ s[i]) * prime;
            }
        }
        else
        {
            for (var i = 0; i < 48; i++)
            {
                hash = (hash ^ s[i]) * prime;
            }

            var mid = len >> 1;
            for (var i = mid - 16; i < mid + 16; i++)
            {
                hash = (hash ^ s[i]) * prime;
            }

            for (var i = len - 32; i < len; i++)
            {
                hash = (hash ^ s[i]) * prime;
            }
        }

        return (hash ^ 0x5A) * prime;
    }

    private readonly record struct AccumulatorKey(string AppId, string Fingerprint);

    private sealed class HotCacheEntry(
        ulong hash, string projectId, string appName, AppTrigger trigger, ErrorSource source,
        string rawType, string rawStack, string rawMessageKey, string rawRouteKey,
        string rawMethodKey, string? rawErrorCode,
        string fingerprint, string normalizedType, string title, string culprit)
    {
        public ulong Hash { get; } = hash;
        public string ProjectId { get; } = projectId;
        public string AppName { get; } = appName;
        public AppTrigger Trigger { get; } = trigger;
        public ErrorSource Source { get; } = source;
        public string RawType { get; } = rawType;
        public string RawStack { get; } = rawStack;
        public string RawMessageKey { get; } = rawMessageKey;
        public string RawRouteKey { get; } = rawRouteKey;
        public string RawMethodKey { get; } = rawMethodKey;
        public string? RawErrorCode { get; } = rawErrorCode;
        public string Fingerprint { get; } = fingerprint;
        public string NormalizedType { get; } = normalizedType;
        public string Title { get; } = title;
        public string Culprit { get; } = culprit;
        public IssueAccumulator? Accumulator;
    }
}
