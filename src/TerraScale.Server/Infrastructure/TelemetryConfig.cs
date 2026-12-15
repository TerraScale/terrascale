using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Routing;
using Sentry;

namespace TerraScale.Server.Infrastructure;

public sealed record TelemetryConfig(string Dsn, string Environment, double TracesSampleRate, string Release)
{
    public const double DefaultTracesSampleRate = 0.0;

    public bool IsEnabled => Dsn.Length > 0;

    public static TelemetryConfig FromEnvironment() => new(
        ServerConfig.ReadSecret(["TS_SENTRY_DSN", "SENTRY_DSN"], ["TS_SENTRY_DSN_FILE", "SENTRY_DSN_FILE"], allowEmpty: true),
        Read("TS_SENTRY_ENVIRONMENT") is { Length: > 0 } environment ? environment
            : Read("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } aspNetCore ? aspNetCore.ToLowerInvariant()
            : "production",
        double.TryParse(Read("TS_SENTRY_TRACES_SAMPLE_RATE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate is >= 0 and <= 1
            ? rate
            : DefaultTracesSampleRate,
        Read("TS_SENTRY_RELEASE") is { Length: > 0 } release ? release : AssemblyRelease());

    public static void ApplyScope(Scope scope, HttpContext context, ServerConfig? config)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(context);
        if (config is not null)
        {
            scope.SetTag("region", config.Region);
            scope.SetTag("node", config.Node);
        }

        scope.SetTag("request_id", context.TraceIdentifier);
        if (RouteText(context, "projectId") is { } projectId)
        {
            scope.SetTag("project_id", projectId);
        }

        if (RouteText(context, "database") is { } database)
        {
            scope.SetTag("database", database);
        }

        scope.SetTag("endpoint", EndpointName(context));
    }

    private static string? RouteText(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text : null;

    private static string EndpointName(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } pattern })
        {
            return $"{context.Request.Method} /{pattern.TrimStart('/')}";
        }

        return endpoint?.DisplayName is { Length: > 0 } name ? name : $"{context.Request.Method} (unmatched)";
    }

    private static string Read(string name) => System.Environment.GetEnvironmentVariable(name)?.Trim() ?? string.Empty;

    private static string AssemblyRelease()
    {
        var assembly = typeof(TelemetryConfig).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        return $"terrascale@{version}";
    }
}

public sealed class TelemetryScopeMiddleware(RequestDelegate next, ServerConfig config)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        SentrySdk.ConfigureScope(scope => TelemetryConfig.ApplyScope(scope, context, config));
        return next(context);
    }
}

internal sealed class SentryShutdownService(IDisposable handle) : IHostedService, IDisposable
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private IDisposable? _handle = handle;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SentrySdk.FlushAsync(FlushTimeout);
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}

internal static class FastRequestId
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const long MaxTimestamp = 0x0000_FFFF_FFFF_FFFFL;

    [ThreadStatic]
    private static ThreadState? _threadState;

    public static string NewString(long unixTimeMilliseconds)
    {
        var ts = (ulong)Math.Clamp(unixTimeMilliseconds, 0L, MaxTimestamp);
        var state = _threadState ??= new ThreadState();
        state.Next(ts, out var randHi, out var randLo);
        return string.Create(26, (ts, randHi, randLo), static (span, s) =>
        {
            var t = s.ts;
            var hi = s.randHi;
            var lo = s.randLo;
            span[0] = Alphabet[(int)(t >> 45) & 31];
            span[1] = Alphabet[(int)(t >> 40) & 31];
            span[2] = Alphabet[(int)(t >> 35) & 31];
            span[3] = Alphabet[(int)(t >> 30) & 31];
            span[4] = Alphabet[(int)(t >> 25) & 31];
            span[5] = Alphabet[(int)(t >> 20) & 31];
            span[6] = Alphabet[(int)(t >> 15) & 31];
            span[7] = Alphabet[(int)(t >> 10) & 31];
            span[8] = Alphabet[(int)(t >> 5) & 31];
            span[9] = Alphabet[(int)t & 31];
            span[10] = Alphabet[(hi >> 11) & 31];
            span[11] = Alphabet[(hi >> 6) & 31];
            span[12] = Alphabet[(hi >> 1) & 31];
            span[13] = Alphabet[(((hi & 1) << 4) | (int)(lo >> 60)) & 31];
            span[14] = Alphabet[(int)(lo >> 55) & 31];
            span[15] = Alphabet[(int)(lo >> 50) & 31];
            span[16] = Alphabet[(int)(lo >> 45) & 31];
            span[17] = Alphabet[(int)(lo >> 40) & 31];
            span[18] = Alphabet[(int)(lo >> 35) & 31];
            span[19] = Alphabet[(int)(lo >> 30) & 31];
            span[20] = Alphabet[(int)(lo >> 25) & 31];
            span[21] = Alphabet[(int)(lo >> 20) & 31];
            span[22] = Alphabet[(int)(lo >> 15) & 31];
            span[23] = Alphabet[(int)(lo >> 10) & 31];
            span[24] = Alphabet[(int)(lo >> 5) & 31];
            span[25] = Alphabet[(int)lo & 31];
        });
    }

    private sealed class ThreadState
    {
        private ulong _lastMs = ulong.MaxValue;
        private ushort _randHi;
        private ulong _randLo;
        private ulong _xorShift;
        private ulong _splitMix;

        public ThreadState()
        {
            Span<byte> seed = stackalloc byte[26];
            RandomNumberGenerator.Fill(seed);
            _randHi = BinaryPrimitives.ReadUInt16BigEndian(seed[..2]);
            _randLo = BinaryPrimitives.ReadUInt64BigEndian(seed[2..10]);
            _xorShift = BinaryPrimitives.ReadUInt64LittleEndian(seed[10..18]);
            _splitMix = BinaryPrimitives.ReadUInt64LittleEndian(seed[18..26]);
            if (_xorShift == 0UL) { _xorShift = 0x9E3779B97F4A7C15UL; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Next(ulong ms, out ushort randHi, out ulong randLo)
        {
            if (ms == _lastMs)
            {
                var lo = unchecked(_randLo + 1UL);
                _randLo = lo;
                if (lo == 0UL) { _randHi = unchecked((ushort)(_randHi + 1)); }
            }
            else
            {
                var first = _lastMs == ulong.MaxValue;
                _lastMs = ms;
                if (!first)
                {
                    var x = _xorShift;
                    x ^= x >> 12;
                    x ^= x << 25;
                    x ^= x >> 27;
                    _xorShift = x;
                    _randLo = unchecked(x * 0x2545F4914F6CDD1DUL);
                    _splitMix = unchecked(_splitMix + 0x9E3779B97F4A7C15UL);
                    var z = _splitMix;
                    z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
                    z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
                    _randHi = (ushort)((z ^ (z >> 31)) >> 48);
                }
            }

            randHi = _randHi;
            randLo = _randLo;
        }
    }
}
