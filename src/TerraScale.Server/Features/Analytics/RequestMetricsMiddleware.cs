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

    private Task InvokeMetered(HttpContext context, ParsedDatabaseRouteFeature route)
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

        Task nextTask;
        try
        {
            nextTask = next(context);
        }
        catch (BadHttpRequestException rejected)
        {
            FinishMetered(context, route, started, request, requestCounter, originalBody, countingFeature, completed: false, rejected.StatusCode);
            throw;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            FinishMetered(context, route, started, request, requestCounter, originalBody, countingFeature, completed: false, StatusCodes.Status499ClientClosedRequest);
            throw;
        }
        catch
        {
            FinishMetered(context, route, started, request, requestCounter, originalBody, countingFeature, completed: false, rejectedStatus: null);
            throw;
        }

        if (nextTask.IsCompletedSuccessfully)
        {
            FinishMetered(context, route, started, request, requestCounter, originalBody, countingFeature, completed: true, rejectedStatus: null);
            return Task.CompletedTask;
        }

        return AwaitMeteredAsync(context, route, started, request, requestCounter, originalBody, countingFeature, nextTask);
    }

    private async Task AwaitMeteredAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        long started,
        HttpRequest request,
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
            FinishMetered(context, route, started, request, requestCounter, originalBody, countingFeature, completed, rejectedStatus);
        }
    }

    private void FinishMetered(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        long started,
        HttpRequest request,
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
            long rowsRead;
            long rowsWritten;
            if (route.HasDocumentWork)
            {
                rowsRead = route.RowsRead;
                rowsWritten = route.RowsWritten;
            }
            else
            {
                var work = context.Features.Get<DocumentWork>();
                rowsRead = work?.RowsRead ?? 0;
                rowsWritten = work?.RowsWritten ?? 0;
            }

            var operations = route.IsBatchWrite ? rowsWritten : 1;
            aggregator.Record(
                projectId,
                AuthorizedDatabase(context, route),
                route.EndpointGroup,
                aggregator.Region,
                status,
                (long)elapsed.TotalMicroseconds,
                bytesIn,
                bytesOut,
                status is >= 200 and < 300 ? rowsRead : 0,
                rowsWritten,
                operations);
        }
        else if (!route.IsBatchWrite)
        {
            context.Features.Get<OperationAllowance>()?.Release(1);
        }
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

public sealed class CountingResponseBodyFeature : IHttpResponseBodyFeature
{
    private IHttpResponseBodyFeature _original;
    private HttpResponse? _response;
    private CountingPipeWriter? _writer;
    private CountingStream? _stream;
    private long _fileBytes;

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
    public const string Backups = "backups";
    public const string Webhooks = "webhooks";
    public const string Analytics = "analytics";
    public const string Billing = "billing";
    public const string Keys = "keys";
    public const string Storage = "storage";
    public const string Other = "other";

    public static bool IsBillable(string group) =>
        group is Documents or Queries or Search or Aggregate or Transactions or Collections or Databases or Realtime or Queues;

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
            ?? Match(sub, "queues", "queues", Queues)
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
