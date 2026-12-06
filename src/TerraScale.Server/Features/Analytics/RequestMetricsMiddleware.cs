using Microsoft.AspNetCore.Http.Features;
using TerraScale.Dashboard.Runtime;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed class RequestMetricsMiddleware(
    RequestDelegate next,
    MetricsAggregator aggregator,
    TimeProvider timeProvider,
    DashboardOptions? dashboard = null)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!MetricsRoute.TryParse(context.Request.Path, out var route) || IsConsoleRead(context))
        {
            await next(context);
            return;
        }

        var started = timeProvider.GetTimestamp();
        var request = context.Request;
        CountingStream? requestCounter = null;
        if (request.ContentLength is null && MayHaveBody(request.Method))
        {
            requestCounter = new CountingStream(request.Body);
            request.Body = requestCounter;
        }

        var originalBody = context.Features.Get<IHttpResponseBodyFeature>();
        CountingStream? responseCounter = null;
        CountingResponseBodyFeature? countingFeature = null;
        if (originalBody is not null)
        {
            responseCounter = new CountingStream(originalBody.Stream);
            countingFeature = new CountingResponseBodyFeature(responseCounter, originalBody);
            context.Features.Set<IHttpResponseBodyFeature>(countingFeature);
        }

        var completed = false;
        int? rejectedStatus = null;
        try
        {
            await next(context);
            if (countingFeature is not null)
            {
                await CompleteQuietlyAsync(countingFeature, IsStreaming(request, route));
            }

            completed = true;
        }
        catch (BadHttpRequestException rejected)
        {
            rejectedStatus = rejected.StatusCode;
            throw;
        }
        finally
        {
            if (countingFeature is not null && originalBody is not null)
            {
                context.Features.Set(originalBody);
            }

            var status = completed ? context.Response.StatusCode : rejectedStatus ?? StatusCodes.Status500InternalServerError;
            if (status is not StatusCodes.Status401Unauthorized and not StatusCodes.Status403Forbidden
                && AuthorizedProject(context, route) is { } projectId)
            {
                var bytesIn = request.ContentLength ?? requestCounter?.BytesRead ?? 0;
                var bytesOut = (responseCounter?.BytesWritten ?? 0) + (countingFeature?.FileBytes ?? 0);
                if (bytesOut == 0)
                {
                    bytesOut = context.Response.ContentLength ?? 0;
                }

                var elapsed = timeProvider.GetElapsedTime(started);
                aggregator.Record(
                    projectId,
                    AuthorizedDatabase(context, route),
                    route.EndpointGroup,
                    aggregator.Region,
                    status,
                    (long)elapsed.TotalMicroseconds,
                    bytesIn,
                    bytesOut);
            }
        }
    }

    private bool IsConsoleRead(HttpContext context) =>
        dashboard is not null
        && IsReadOnly(context.Request)
        && dashboard.IsConsoleInternal(context);

    private static bool IsReadOnly(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            return true;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        var path = (request.Path.Value ?? string.Empty).TrimEnd('/');
        return path.EndsWith("/query", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/live", StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask CompleteQuietlyAsync(CountingResponseBodyFeature feature, bool streaming)
    {
        if (!streaming)
        {
            await feature.CompleteAsync();
            return;
        }

        try
        {
            await feature.CompleteAsync();
        }
        catch (IOException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static bool IsStreaming(HttpRequest request, MetricsRoute route)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.Equals(route.EndpointGroup, EndpointGroups.Realtime, StringComparison.Ordinal))
        {
            return true;
        }

        var path = (request.Path.Value ?? string.Empty).TrimEnd('/');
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

public sealed class CountingResponseBodyFeature(Stream counter, IHttpResponseBodyFeature original)
    : StreamResponseBodyFeature(counter, original)
{
    private long _fileBytes;

    public long FileBytes => Interlocked.Read(ref _fileBytes);

    public override async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await Writer.FlushAsync(cancellationToken);
        await PriorFeature!.SendFileAsync(path, offset, count, cancellationToken);
        var sent = count ?? Math.Max(0, new FileInfo(path).Length - offset);
        Interlocked.Add(ref _fileBytes, sent);
    }
}

public readonly record struct MetricsRoute(string? ProjectId, string? Database, string EndpointGroup)
{
    private const int MaxSegments = 8;

    public static bool TryParse(PathString path, out MetricsRoute route)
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

            var projectId = span[ranges[1]].ToString();
            if (!Identifiers.IsValidDocumentId(projectId))
            {
                return false;
            }

            var resource = ranges[2..count];
            route = new MetricsRoute(projectId, DatabaseName(span, resource), EndpointGroups.ClassifySection(span, resource));
            return true;
        }

        if (!first.Equals("databases", StringComparison.OrdinalIgnoreCase) && !first.Equals("buckets", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = ranges[..count];
        route = new MetricsRoute(null, DatabaseName(span, segments), EndpointGroups.ClassifySection(span, segments));
        return true;
    }

    private static string? DatabaseName(ReadOnlySpan<char> path, ReadOnlySpan<Range> resource)
    {
        if (resource.Length < 2 || !path[resource[0]].Equals("databases", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = path[resource[1]].ToString();
        return Identifiers.IsValidName(name) ? name : null;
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
        !string.Equals(group, Analytics, StringComparison.Ordinal) && !string.Equals(group, Billing, StringComparison.Ordinal);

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
            ?? Match(sub, "events", "stream", Realtime)
            ?? Match(sub, "live", "live", Realtime)
            ?? Match(sub, "webhooks", "webhooks", Webhooks)
            ?? Databases;
    }

    private static string ClassifyCollection(ReadOnlySpan<char> action) =>
        Match(action, "documents", "documents", Documents)
            ?? Match(action, "query", "query", Queries)
            ?? Match(action, "search", "search", Search)
            ?? Match(action, "aggregate", "aggregate", Aggregate)
            ?? Match(action, "events", "stream", Realtime)
            ?? Match(action, "live", "live", Realtime)
            ?? Collections;

    private static string? Match(ReadOnlySpan<char> segment, string first, string second, string group) =>
        segment.Equals(first, StringComparison.OrdinalIgnoreCase) || segment.Equals(second, StringComparison.OrdinalIgnoreCase) ? group : null;
}
