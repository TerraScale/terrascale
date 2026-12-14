using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Analytics;

internal sealed record DocumentWork(long RowsRead = 0, long RowsWritten = 0);

public sealed class RequestMetricsMiddleware(
    RequestDelegate next,
    MetricsAggregator aggregator,
    TimeProvider timeProvider,
    DashboardOptions? dashboard = null)
{
    [ThreadStatic]
    private static CountingResponseBodyFeature? spareFeature;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!MetricsRoute.TryParseFast(context.Request.Path, out var route) || IsConsoleRead(context))
        {
            return next(context);
        }

        return InvokeMeteredAsync(context, route);
    }

    private static CountingResponseBodyFeature RentFeature(IHttpResponseBodyFeature original, HttpResponse response)
    {
        if (spareFeature is not { } feature)
        {
            return new CountingResponseBodyFeature(original, response);
        }

        spareFeature = null;
        feature.Init(original, response);
        return feature;
    }

    private async Task InvokeMeteredAsync(HttpContext context, ParsedMetricsRoute route)
    {
        var started = timeProvider.GetTimestamp();
        var request = context.Request;
        CountingStream? requestCounter = null;
        if (request.ContentLength is null && MayHaveBody(request.Method))
        {
            requestCounter = new CountingStream(request.Body);
            request.Body = requestCounter;
        }

        var originalBody = context.Features.Get<IHttpResponseBodyFeature>();
        CountingResponseBodyFeature? countingFeature = null;
        if (originalBody is not null)
        {
            countingFeature = RentFeature(originalBody, context.Response);
            context.Features.Set<IHttpResponseBodyFeature>(countingFeature);
            if (route.EndpointGroup == EndpointGroups.Realtime)
            {
                context.Features.Set(countingFeature);
            }
        }

        var completed = false;
        int? rejectedStatus = null;
        try
        {
            await next(context);
            completed = true;
        }
        catch (BadHttpRequestException rejected)
        {
            rejectedStatus = rejected.StatusCode;
            throw;
        }
        finally
        {
            var bytesOut = countingFeature?.BytesWritten ?? 0;
            if (countingFeature is not null && originalBody is not null)
            {
                context.Features.Set(originalBody);
                if (countingFeature.TryReset())
                {
                    spareFeature = countingFeature;
                }
            }

            var status = completed ? context.Response.StatusCode : rejectedStatus ?? StatusCodes.Status500InternalServerError;
            if (status is not StatusCodes.Status401Unauthorized and not StatusCodes.Status402PaymentRequired and not StatusCodes.Status403Forbidden
                && AuthorizedProject(context, route) is { } projectId)
            {
                var bytesIn = request.ContentLength ?? requestCounter?.BytesRead ?? 0;
                if (bytesOut == 0)
                {
                    bytesOut = context.Response.ContentLength ?? 0;
                }

                var elapsed = timeProvider.GetElapsedTime(started);
                var work = context.Features.Get<DocumentWork>();
                var operations = route.IsBatchWrite ? work?.RowsWritten ?? 0 : 1;
                aggregator.Record(
                    projectId,
                    AuthorizedDatabase(context, route),
                    route.EndpointGroup,
                    aggregator.Region,
                    status,
                    (long)elapsed.TotalMicroseconds,
                    bytesIn,
                    bytesOut,
                    status is >= 200 and < 300 ? work?.RowsRead ?? 0 : 0,
                    work?.RowsWritten ?? 0,
                    operations);
            }
            else if (!route.IsBatchWrite)
            {
                context.Features.Get<OperationAllowance>()?.Release(1);
            }
        }
    }

    private bool IsConsoleRead(HttpContext context) =>
        dashboard is not null
        && context.Request.Headers.ContainsKey(DashboardOptions.ConsoleHeader)
        && IsReadOnly(context.Request)
        && dashboard.IsConsoleInternal(context);

    internal static bool IsReadOnly(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        var path = (request.Path.Value ?? string.Empty).AsSpan().TrimEnd('/');
        return path.EndsWith("/query", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/live", StringComparison.OrdinalIgnoreCase);
    }

    private static string? AuthorizedProject(HttpContext context, ParsedMetricsRoute route)
    {
        if (!context.Items.TryGetValue(RequestAuth.AnalyticsProjectItem, out var stamped) || stamped is not string projectId)
        {
            return null;
        }

        return !route.HasProjectId || projectId.AsSpan().Equals(route.PathValue.AsSpan(1)[route.ProjectId], StringComparison.Ordinal)
            ? projectId
            : null;
    }

    private static string? AuthorizedDatabase(HttpContext context, ParsedMetricsRoute route) =>
        route.HasDatabase
        && context.Items.TryGetValue(RequestAuth.AnalyticsDatabaseItem, out var stamped)
        && stamped is string authorized
        && authorized.AsSpan().Equals(route.PathValue.AsSpan(1)[route.Database], StringComparison.Ordinal)
            ? authorized
            : null;

    public static bool IsStreaming(HttpRequest request, MetricsRoute route)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.Equals(route.EndpointGroup, EndpointGroups.Realtime, StringComparison.Ordinal))
        {
            return true;
        }

        var path = (request.Path.Value ?? string.Empty).AsSpan().TrimEnd('/');
        if (path.EndsWith("/events", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var accept in request.Headers.Accept)
        {
            if (accept is not null && accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string? AuthorizedProject(HttpContext context, MetricsRoute route)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Items.TryGetValue(RequestAuth.AnalyticsProjectItem, out var stamped) || stamped is not string projectId)
        {
            return null;
        }

        return route.ProjectId is null || string.Equals(projectId, route.ProjectId, StringComparison.Ordinal) ? projectId : null;
    }

    public static string? AuthorizedDatabase(HttpContext context, MetricsRoute route)
    {
        ArgumentNullException.ThrowIfNull(context);
        return route.Database is { } database
            && context.Items.TryGetValue(RequestAuth.AnalyticsDatabaseItem, out var stamped)
            && stamped is string authorized
            && string.Equals(authorized, database, StringComparison.Ordinal)
                ? database
                : null;
    }

    private static bool MayHaveBody(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
}

public sealed class CountingResponseBodyFeature : IHttpResponseBodyFeature
{
    private IHttpResponseBodyFeature _original;
    private HttpResponse? _response;
    private CountingPipeWriter? _writer;
    private CountingStream? _stream;
    private long _fileBytes;

    public CountingResponseBodyFeature(IHttpResponseBodyFeature original)
    {
        _original = original;
    }

    internal CountingResponseBodyFeature(IHttpResponseBodyFeature original, HttpResponse response)
    {
        _original = original;
        _response = response;
    }

    internal void Init(IHttpResponseBodyFeature original, HttpResponse response)
    {
        _original = original;
        _response = response;
    }

    internal bool TryReset()
    {
        if (_writer is not null || _stream is not null || Interlocked.Read(ref _fileBytes) != 0)
        {
            return false;
        }

        _original = null!;
        _response = null;
        return true;
    }

    public long FileBytes => Interlocked.Read(ref _fileBytes);

    public long BytesWritten =>
        (_writer?.BytesWritten ?? 0) + (_stream?.BytesWritten ?? 0) + Interlocked.Read(ref _fileBytes);

    public Stream Stream => _stream ??= new CountingStream(_original.Stream);

    public PipeWriter Writer
    {
        get
        {
            if (_writer is null
                && _stream is null
                && _response?.ContentLength is >= 0
                && !_response.Headers.ContainsKey("Content-Encoding"))
            {
                return _original.Writer;
            }

            return _writer ??= new CountingPipeWriter(_original.Writer);
        }
    }

    public void DisableBuffering() => _original.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => _original.StartAsync(cancellationToken);

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        if (_writer is not null)
        {
            await _writer.FlushAsync(cancellationToken);
        }

        await _original.SendFileAsync(path, offset, count, cancellationToken);
        var sent = count ?? Math.Max(0, new FileInfo(path).Length - offset);
        Interlocked.Add(ref _fileBytes, sent);
    }

    public Task CompleteAsync() => _original.CompleteAsync();

    private sealed class CountingPipeWriter(PipeWriter inner) : PipeWriter
    {
        private long _bytes;

        public long BytesWritten => Interlocked.Read(ref _bytes);

        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => inner.UnflushedBytes;

        public override void Advance(int bytes)
        {
            if (bytes > 0)
            {
                Interlocked.Add(ref _bytes, bytes);
            }

            inner.Advance(bytes);
        }

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            inner.FlushAsync(cancellationToken);

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.Length > 0)
            {
                Interlocked.Add(ref _bytes, source.Length);
            }

            return inner.WriteAsync(source, cancellationToken);
        }
    }
}

internal readonly record struct ParsedMetricsRoute(
    string PathValue,
    Range ProjectId,
    bool HasProjectId,
    Range Database,
    bool HasDatabase,
    string EndpointGroup,
    bool IsBatchWrite);

public readonly record struct MetricsRoute(string? ProjectId, string? Database, string EndpointGroup)
{
    private const int MaxSegments = 8;

    internal static bool TryParseFast(PathString path, out ParsedMetricsRoute route)
    {
        route = default;
        var value = path.Value;
        if (value is null || value.Length < 2 || value[0] != '/')
        {
            return false;
        }

        var span = value.AsSpan(1);
        Span<Range> ranges = stackalloc Range[MaxSegments];
        var count = span.Split(ranges, '/', StringSplitOptions.RemoveEmptyEntries);
        if (count < 1)
        {
            return false;
        }

        var first = span[ranges[0]];
        if (first.Equals("projects", StringComparison.OrdinalIgnoreCase))
        {
            if (count < 2)
            {
                return false;
            }

            var projectIdRange = ranges[1];
            if (!IsValidDocumentIdSpan(span[projectIdRange]))
            {
                return false;
            }

            var resource = ranges[2..count];
            var hasDatabase = TryGetDatabaseRange(span, resource, out var databaseRange);
            route = new ParsedMetricsRoute(
                value,
                projectIdRange,
                HasProjectId: true,
                databaseRange,
                hasDatabase,
                EndpointGroups.ClassifySection(span, resource),
                IsBatchWrite(span, resource));
            return true;
        }

        if (!ApiKeyScopePolicy.IsProjectInferredRoot(first))
        {
            return false;
        }

        var segments = ranges[..count];
        var hasInferredDatabase = TryGetDatabaseRange(span, segments, out var inferredDatabaseRange);
        route = new ParsedMetricsRoute(
            value,
            default,
            HasProjectId: false,
            inferredDatabaseRange,
            hasInferredDatabase,
            EndpointGroups.ClassifySection(span, segments),
            IsBatchWrite(span, segments));
        return true;
    }

    public static bool TryParse(PathString path, out MetricsRoute route)
    {
        if (!TryParseFast(path, out var parsed))
        {
            route = default;
            return false;
        }

        var span = parsed.PathValue.AsSpan(1);
        route = new MetricsRoute(
            parsed.HasProjectId ? span[parsed.ProjectId].ToString() : null,
            parsed.HasDatabase ? span[parsed.Database].ToString() : null,
            parsed.EndpointGroup);
        return true;
    }

    private static bool IsBatchWrite(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource) =>
        resource.Length >= 3 && path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase)
        && (path[resource[2]].Equals("transactions", StringComparison.OrdinalIgnoreCase)
            || (resource.Length >= 6 && path[resource[2]].Equals("collections", StringComparison.OrdinalIgnoreCase)
                && path[resource[4]].Equals("bulk", StringComparison.OrdinalIgnoreCase)));

    private static bool TryGetDatabaseRange(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource, out Range databaseRange)
    {
        if (resource.Length < 2 || !path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            databaseRange = default;
            return false;
        }

        var nameRange = resource[1];
        if (!IsValidNameSpan(path[nameRange]))
        {
            databaseRange = default;
            return false;
        }

        databaseRange = nameRange;
        return true;
    }

    private static bool IsValidDocumentIdSpan(ReadOnlySpan<char> value)
    {
        if (value.Length is < 1 or > 128)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidNameSpan(ReadOnlySpan<char> value)
    {
        if (value.Length is < 1 or > 63 || !char.IsAsciiLetterLower(value[0]))
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }
}

public static class EndpointGroups
{
    public const string Documents = "documents";
    public const string Queries = "queries";
    public const string Search = "search";
    public const string Aggregate = "aggregate";
    public const string Transactions = "transactions";
    public const string Collections = "collections";
    public const string Databases = "databases";
    public const string Files = "files";
    public const string Realtime = "realtime";
    public const string Backups = "backups";
    public const string Webhooks = "webhooks";
    public const string Analytics = "analytics";
    public const string Billing = "billing";
    public const string Keys = "keys";
    public const string Storage = "storage";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } =
    [
        Documents, Queries, Search, Aggregate, Transactions, Collections, Databases, Files,
        Realtime, Backups, Webhooks, Analytics, Billing, Keys, Storage, Other,
    ];

    public static bool IsBillable(string group) =>
        group is Documents or Queries or Search or Aggregate or Transactions or Collections or Databases or Realtime;

    public static string Classify(ReadOnlySpan<char> path, ReadOnlySpan<Range> segments) =>
        segments.Length < 3 ? Other : ClassifySection(path, segments[2..]);

    public static string ClassifySection(ReadOnlySpan<char> path, ReadOnlySpan<Range> segments)
    {
        if (segments.Length < 1)
        {
            return Other;
        }

        var section = path[segments[0]];
        if (section.Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifyDatabase(path, segments);
        }

        return Match(section, "buckets", "files", Files)
            ?? Match(section, "keys", "oauth", Keys)
            ?? Match(section, "backups", "backups", Backups)
            ?? Match(section, "webhooks", "webhooks", Webhooks)
            ?? Match(section, "analytics", "metrics", Analytics)
            ?? Match(section, "usage", "billing", Billing)
            ?? Match(section, "subscription", "subscription", Billing)
            ?? Match(section, "storage", "storage", Storage)
            ?? Match(section, "events", "stream", Realtime)
            ?? Match(section, "realtime", "realtime", Realtime)
            ?? Other;
    }

    private static string ClassifyDatabase(ReadOnlySpan<char> path, ReadOnlySpan<Range> segments)
    {
        if (segments.Length < 3)
        {
            return Databases;
        }

        var sub = path[segments[2]];
        if (sub.Equals("collections", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length < 5 ? Collections : ClassifyCollection(path[segments[4]]);
        }

        return Match(sub, "transactions", "transactions", Transactions)
            ?? Match(sub, "backups", "backups", Backups)
            ?? Match(sub, "storage", "evict", Storage)
            ?? Match(sub, "hydrate", "hydrate", Storage)
            ?? Match(sub, "events", "stream", Realtime)
            ?? Match(sub, "live", "live", Realtime)
            ?? Match(sub, "webhooks", "webhooks", Webhooks)
            ?? Databases;
    }

    private static string ClassifyCollection(ReadOnlySpan<char> action) =>
        Match(action, "documents", "bulk", Documents)
            ?? Match(action, "query", "count", Queries)
            ?? Match(action, "search", "search", Search)
            ?? Match(action, "aggregate", "aggregate", Aggregate)
            ?? Match(action, "events", "stream", Realtime)
            ?? Match(action, "live", "live", Realtime)
            ?? Collections;

    private static string? Match(ReadOnlySpan<char> segment, string first, string second, string group) =>
        segment.Equals(first, StringComparison.OrdinalIgnoreCase) || segment.Equals(second, StringComparison.OrdinalIgnoreCase) ? group : null;
}
