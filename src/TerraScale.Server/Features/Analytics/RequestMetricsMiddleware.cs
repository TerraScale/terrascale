using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Errors;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Analytics;

internal sealed record DocumentWork(long RowsRead = 0, long RowsWritten = 0);

public sealed class RequestMetricsMiddleware(
    RequestDelegate next,
    MetricsAggregator aggregator,
    TimeProvider timeProvider,
    EndpointNames names,
    ErrorRecorder errorRecorder,
    DashboardOptions? dashboard = null)
{
    [ThreadStatic]
    private static CountingResponseBodyFeature? spareFeature;

    [ThreadStatic]
    private static CountingStream? spareRequestStream;

    private readonly Func<object, Task> _markResponseStarted = state =>
    {
        ((ParsedDatabaseRouteFeature)state).ResponseStartedAt = timeProvider.GetTimestamp();
        return Task.CompletedTask;
    };

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ParsedDatabaseRouteFeature.GetOrParse(context) is not { } route || IsConsoleRead(context, route))
        {
            return next(context);
        }

        return InvokeMetered(context, route);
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

    private static CountingStream RentRequestStream(Stream original)
    {
        if (spareRequestStream is not { } stream)
        {
            return new CountingStream(original);
        }

        spareRequestStream = null;
        stream.Reset(original);
        return stream;
    }

    private Task InvokeMetered(HttpContext context, ParsedDatabaseRouteFeature route)
    {
        var started = timeProvider.GetTimestamp();
        context.Response.OnStarting(_markResponseStarted, route);
        var request = context.Request;
        route.EndpointKey = names.KeyFor(context.GetEndpoint(), request.Method);
        CountingStream? requestCounter = null;
        Stream? originalRequestBody = null;
        if (request.ContentLength is null && MayHaveBody(request.Method))
        {
            originalRequestBody = request.Body;
            requestCounter = RentRequestStream(originalRequestBody);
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

        Task nextTask;
        try
        {
            nextTask = next(context);
        }
        catch (BadHttpRequestException rejected)
        {
            FinishMetered(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, completed: false, rejected.StatusCode);
            throw;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            FinishMetered(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, completed: false, StatusCodes.Status499ClientClosedRequest);
            throw;
        }
        catch
        {
            FinishMetered(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, completed: false, rejectedStatus: null);
            throw;
        }

        if (nextTask.IsCompletedSuccessfully)
        {
            FinishMetered(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, completed: true, rejectedStatus: null);
            return Task.CompletedTask;
        }

        return AwaitMeteredAsync(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, nextTask);
    }

    private async Task AwaitMeteredAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        long started,
        HttpRequest request,
        Stream? originalRequestBody,
        CountingStream? requestCounter,
        IHttpResponseBodyFeature? originalBody,
        CountingResponseBodyFeature? countingFeature,
        Task nextTask)
    {
        var completed = false;
        int? rejectedStatus = null;
        try
        {
            await nextTask;
            completed = true;
        }
        catch (BadHttpRequestException rejected)
        {
            rejectedStatus = rejected.StatusCode;
            throw;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            rejectedStatus = StatusCodes.Status499ClientClosedRequest;
            throw;
        }
        finally
        {
            FinishMetered(context, route, started, request, originalRequestBody, requestCounter, originalBody, countingFeature, completed, rejectedStatus);
        }
    }

    private void FinishMetered(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        long started,
        HttpRequest request,
        Stream? originalRequestBody,
        CountingStream? requestCounter,
        IHttpResponseBodyFeature? originalBody,
        CountingResponseBodyFeature? countingFeature,
        bool completed,
        int? rejectedStatus)
    {
        var bytesOut = countingFeature?.BytesWritten ?? 0;
        if (countingFeature is not null && originalBody is not null)
        {
            context.Features.Set(originalBody);
            if (route.EndpointGroup == EndpointGroups.Realtime)
            {
                context.Features.Set<CountingResponseBodyFeature>(null);
            }

            if (countingFeature.TryReset(completed))
            {
                spareFeature = countingFeature;
            }
        }

        var countedBytesIn = requestCounter?.BytesRead ?? 0;
        if (requestCounter is not null && originalRequestBody is not null && completed)
        {
            request.Body = originalRequestBody;
            requestCounter.Reset(null);
            spareRequestStream = requestCounter;
        }

        var status = completed ? context.Response.StatusCode : rejectedStatus ?? StatusCodes.Status500InternalServerError;
        var projectId = AuthorizedProject(context, route);
        if (projectId is not null && status >= StatusCodes.Status400BadRequest && status != StatusCodes.Status499ClientClosedRequest
            && !RequestErrorContext.IsAnsweredElsewhere(context))
        {
            errorRecorder.RecordRequest(projectId, request.Method, RouteTemplate(context), status, RequestErrorContext.GetCode(context));
        }

        if (status is not StatusCodes.Status401Unauthorized and not StatusCodes.Status402PaymentRequired and not StatusCodes.Status403Forbidden
            && projectId is not null)
        {
            var bytesIn = request.ContentLength ?? countedBytesIn;
            if (bytesOut == 0)
            {
                bytesOut = context.Response.ContentLength ?? 0;
            }

            var latencyUs = ResponseLatencyUs(route, started, status);
            var rowsRead = route.RowsRead;
            var rowsWritten = route.RowsWritten;

            var serverOrAbort = status >= StatusCodes.Status500InternalServerError
                || status == StatusCodes.Status499ClientClosedRequest;
            var operations = route.IsBatchWrite
                ? rowsWritten
                : serverOrAbort && rowsWritten == 0
                    ? 0
                    : 1;
            if (serverOrAbort && !route.IsBatchWrite && rowsWritten == 0 && rowsRead == 0)
            {
                OperationAllowance.Get(context, route)?.Release(1);
            }

            var owner = route.TryGetProjectAccess(route.HasProjectId ? projectId : string.Empty, out var access)
                && access is AuthorizedProjectAccess granted && granted.Project.Id == projectId
                ? granted.Project.OwnerId
                : OperationAllowance.Get(context, route)?.OwnerId;
            aggregator.Record(
                projectId,
                AuthorizedDatabase(context, route),
                route.EndpointGroup,
                route.EndpointKey ?? names.UnmatchedKey(route.EndpointGroup, status),
                aggregator.Region,
                status,
                latencyUs,
                bytesIn,
                bytesOut,
                status is >= 200 and < 300 ? rowsRead : 0,
                rowsWritten,
                operations,
                owner);
        }
        else if (!route.IsBatchWrite)
        {
            OperationAllowance.Get(context, route)?.Release(1);
        }
    }

    private long ResponseLatencyUs(ParsedDatabaseRouteFeature route, long started, int status)
    {
        var responded = route.ResponseStartedAt;
        if (responded == 0 && status == StatusCodes.Status499ClientClosedRequest)
        {
            return -1;
        }

        return (long)timeProvider.GetElapsedTime(started, responded == 0 ? timeProvider.GetTimestamp() : responded).TotalMicroseconds;
    }

    private bool IsConsoleRead(HttpContext context, ParsedDatabaseRouteFeature route) =>
        dashboard is not null
        && context.Request.Headers.ContainsKey(DashboardOptions.ConsoleHeader)
        && IsReadOnly(context.Request, route)
        && dashboard.IsConsoleInternal(context);

    internal static bool IsReadOnly(HttpRequest request, ParsedDatabaseRouteFeature? route = null)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        if (route is not null)
        {
            return route.IsReadOnlyPostPath;
        }

        var path = (request.Path.Value ?? string.Empty).AsSpan().TrimEnd('/');
        return path.EndsWith("/query", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/vector-search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/live", StringComparison.OrdinalIgnoreCase);
    }

    private static string RouteTemplate(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } route }
            ? route
            : "(unmatched)";

    private static string? AuthorizedProject(HttpContext context, ParsedDatabaseRouteFeature route)
    {
        if (RequestAuth.GetAuthorizedProject(context, route) is not { } projectId)
        {
            return null;
        }

        return !route.HasProjectId || projectId.AsSpan().Equals(route.ProjectIdSpan, StringComparison.Ordinal)
            ? projectId
            : null;
    }

    private static string? AuthorizedDatabase(HttpContext context, ParsedDatabaseRouteFeature route) =>
        route.HasMetricsDatabase
        && RequestAuth.GetAuthorizedDatabase(context, route) is { } authorized
        && authorized.AsSpan().Equals(route.DatabaseSpan, StringComparison.Ordinal)
            ? authorized
            : null;

    private static bool MayHaveBody(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
}

public sealed class CountingResponseBodyFeature : IHttpResponseBodyFeature, IDisposable
{
    private IHttpResponseBodyFeature _original;
    private HttpResponse? _response;
    private CountingPipeWriter? _writer;
    private CountingStream? _stream;
    private bool _writerActive;
    private bool _streamActive;
    private long _fileBytes;

    public void Dispose() => _stream?.Dispose();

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

    internal bool TryReset(bool completed)
    {
        if (!completed)
        {
            return false;
        }

        if (_writerActive)
        {
            _writer!.Reset(null);
            _writerActive = false;
        }

        if (_streamActive)
        {
            _stream!.Reset(null);
            _streamActive = false;
        }

        Volatile.Write(ref _fileBytes, 0);
        _original = null!;
        _response = null;
        return true;
    }

    public long BytesWritten =>
        (_writerActive ? _writer!.BytesWritten : 0)
        + (_streamActive ? _stream!.BytesWritten : 0)
        + Volatile.Read(ref _fileBytes);

    public Stream Stream
    {
        get
        {
            if (!_streamActive)
            {
                if (_stream is null)
                {
                    _stream = new CountingStream(_original.Stream);
                }
                else
                {
                    _stream.Reset(_original.Stream);
                }

                _streamActive = true;
            }

            return _stream!;
        }
    }

    public PipeWriter Writer
    {
        get
        {
            if (!_writerActive
                && !_streamActive
                && _response?.ContentLength is >= 0
                && !_response.Headers.ContainsKey("Content-Encoding"))
            {
                return _original.Writer;
            }

            if (!_writerActive)
            {
                if (_writer is null)
                {
                    _writer = new CountingPipeWriter(_original.Writer);
                }
                else
                {
                    _writer.Reset(_original.Writer);
                }

                _writerActive = true;
            }

            return _writer!;
        }
    }

    public void DisableBuffering() => _original.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => _original.StartAsync(cancellationToken);

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        if (_writerActive)
        {
            await _writer!.FlushAsync(cancellationToken);
        }

        await _original.SendFileAsync(path, offset, count, cancellationToken);
        var sent = count ?? Math.Max(0, new FileInfo(path).Length - offset);
        Volatile.Write(ref _fileBytes, _fileBytes + sent);
    }

    public Task CompleteAsync() => _original.CompleteAsync();

    private sealed class CountingPipeWriter(PipeWriter inner) : PipeWriter
    {
        private PipeWriter _inner = inner;
        private long _bytes;

        public long BytesWritten => Volatile.Read(ref _bytes);

        internal void Reset(PipeWriter? inner)
        {
            _inner = inner!;
            Volatile.Write(ref _bytes, 0);
        }

        public override bool CanGetUnflushedBytes => _inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => _inner.UnflushedBytes;

        public override void Advance(int bytes)
        {
            if (bytes > 0)
            {
                Volatile.Write(ref _bytes, _bytes + bytes);
            }

            _inner.Advance(bytes);
        }

        public override void CancelPendingFlush() => _inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => _inner.CompleteAsync(exception);

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            _inner.FlushAsync(cancellationToken);

        public override Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.Length > 0)
            {
                Volatile.Write(ref _bytes, _bytes + source.Length);
            }

            return _inner.WriteAsync(source, cancellationToken);
        }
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
    public const string Queues = "queues";
    public const string Realtime = "realtime";
    public const string Functions = "functions";
    public const string Backups = "backups";
    public const string Webhooks = "webhooks";
    public const string Analytics = "analytics";
    public const string Billing = "billing";
    public const string Keys = "keys";
    public const string Storage = "storage";
    public const string Other = "other";

    public static readonly string[] All = [Documents, Queries, Search, Aggregate, Transactions, Collections, Databases, Files, Queues, Realtime, Functions, Backups, Webhooks, Analytics, Billing, Keys, Storage, Other];

    public static string? AreaOf(string group) => group switch
    {
        Documents => "Documents",
        Queries => "Queries",
        Search => "Search",
        Aggregate => "Aggregations",
        Transactions => "Transactions",
        Collections => "Collections",
        Databases => "Databases",
        Files => "Files",
        Queues => "Queues",
        Realtime => "Realtime",
        Functions => "Functions",
        Backups => "Backups",
        Webhooks => "Webhooks",
        Analytics => "Analytics",
        Billing => "Billing",
        Keys => "API keys",
        Storage => "Storage",
        Other => null,
        var unknown => unknown,
    };

    public static bool IsBillable(string group) =>
        group is Documents or Queries or Search or Aggregate or Transactions or Collections or Databases or Realtime or Queues or Functions;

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
            ?? Match(section, "realtime", "channels", Realtime)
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
            ?? Match(sub, "queues", "topics", Queues)
            ?? Match(sub, "channels", "channels", Realtime)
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
            ?? Match(action, "search", "vector-search", Search)
            ?? Match(action, "aggregate", "aggregate", Aggregate)
            ?? Match(action, "events", "stream", Realtime)
            ?? Match(action, "live", "live", Realtime)
            ?? Collections;

    private static string? Match(ReadOnlySpan<char> segment, string first, string second, string group) =>
        segment.Equals(first, StringComparison.OrdinalIgnoreCase) || segment.Equals(second, StringComparison.OrdinalIgnoreCase) ? group : null;
}
