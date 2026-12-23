using System.Globalization;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed record EndpointPart(string Label, string? Method, string? Route, long Requests, long Errors);

public sealed record EndpointRow(
    string Key,
    string Name,
    string? Method,
    string? Route,
    string? Area,
    long Requests,
    long Errors,
    double P95Ms,
    double AvgMs,
    long LatencySamples,
    long BytesOut,
    string? Hint,
    IReadOnlyList<EndpointPart> Parts)
{
    public const long PercentileSamples = 20;

    public bool IsNamed => Method is not null;

    public bool IsNotRecorded => string.Equals(Key, AnalyticsRouteStat.NotRecordedKind, StringComparison.Ordinal);

    public string? RouteDisplay => Route is { } route ? EndpointRows.ShortRoute(route) : null;

    public bool NeedsAverageNote => LatencySamples is > 0 and < PercentileSamples;

    public IEnumerable<string> RouteSegments => EndpointRows.RouteSegments(RouteDisplay);

    public double ErrorRate => Requests == 0 ? 0 : (double)Errors / Requests;

    public EndpointLatency Latency => LatencySamples switch
    {
        >= PercentileSamples when P95Ms > 0 => new EndpointLatency(AnalyticsRoutes.Milliseconds(P95Ms), "95% of the answers are faster than this", false),
        > 0 and < PercentileSamples => new EndpointLatency(
            AnalyticsRoutes.Milliseconds(AvgMs) + " avg",
            string.Create(CultureInfo.InvariantCulture, $"Average of {LatencySamples} timed {(LatencySamples == 1 ? "request" : "requests")}; p95 needs at least {PercentileSamples}"),
            true),
        > 0 => new EndpointLatency(
            AnalyticsRoutes.Milliseconds(AvgMs) + " avg",
            string.Create(CultureInfo.InvariantCulture, $"Average of {LatencySamples} timed requests across several addresses"),
            true),
        _ => new EndpointLatency(
            "Not timed",
            Requests > 0 ? "Live streams stay open, so they have no response time" : "No requests in this range",
            false),
    };

    public double SortLatency => LatencySamples >= PercentileSamples && P95Ms > 0 ? P95Ms : AvgMs;
}

public sealed record EndpointLatency(string Text, string Title, bool IsAverage);

public static class EndpointRows
{
    private const string ProjectPrefix = "/projects/{projectId}";

    private const string AreaWithoutName = "Project settings, team, apps, tenants and sign-in";

    public static IReadOnlyList<EndpointRow> From(ProjectAnalytics? analytics)
    {
        if (analytics is null)
        {
            return [];
        }

        var routes = analytics.Routes ?? [.. analytics.Endpoints.Select(FromGroup)];
        var rows = new List<EndpointRow>(routes.Count);
        var grouped = new Dictionary<string, List<AnalyticsRouteStat>>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            if (route.Requests <= 0)
            {
                continue;
            }

            if (route.Kind == AnalyticsRouteStat.RouteKind && route.Method is not null)
            {
                rows.Add(new EndpointRow(
                    route.Method + " " + route.Route,
                    route.Name,
                    route.Method,
                    route.Route,
                    route.Area,
                    route.Requests,
                    route.Errors,
                    route.P95Ms,
                    route.AvgMs,
                    route.LatencySamples,
                    route.BytesOut,
                    null,
                    []));
                continue;
            }

            if (!grouped.TryGetValue(route.Kind, out var members))
            {
                grouped[route.Kind] = members = [];
            }

            members.Add(route);
        }

        foreach (var (kind, members) in grouped)
        {
            rows.Add(Group(kind, members));
        }

        rows.Sort(static (a, b) => b.Requests != a.Requests ? b.Requests.CompareTo(a.Requests) : string.CompareOrdinal(a.Key, b.Key));
        return NotRecordedLast(rows);
    }

    public static IReadOnlyList<EndpointRow> NotRecordedLast(IEnumerable<EndpointRow> rows) =>
        [.. rows.Where(static row => !row.IsNotRecorded), .. rows.Where(static row => row.IsNotRecorded)];

    public static string ShortRoute(string route) =>
        route.StartsWith(ProjectPrefix + "/", StringComparison.Ordinal) ? route[ProjectPrefix.Length..] : route;

    public const string AverageNote = "avg is the average response time, shown until an endpoint has 20 timed requests. From then on the column shows p95: 95% of requests were at least that fast.";

    public static string NotRecordedLabel(DateTimeOffset? from) => from is { } date
        ? $"Not recorded (before {SwitchTime(date)})"
        : "Not recorded";

    public static IEnumerable<string> RouteSegments(string? route) =>
        (route ?? string.Empty).Split('/').Select(static (segment, index) => index == 0 ? segment : "/" + segment);

    private static string SwitchTime(DateTimeOffset date) =>
        date.ToUniversalTime().ToString("MMM d, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static EndpointRow Group(string kind, List<AnalyticsRouteStat> members)
    {
        var requests = members.Sum(static member => member.Requests);
        var errors = members.Sum(static member => member.Errors);
        var bytesOut = members.Sum(static member => member.BytesOut);
        var samples = members.Sum(static member => member.LatencySamples);
        var avg = samples == 0 ? 0 : members.Sum(static member => member.AvgMs * member.LatencySamples) / samples;
        var p95 = members.Count == 1 ? members[0].P95Ms : 0;
        var from = members.Select(static member => member.RecordedFrom).Where(static value => value is not null).Max();
        var parts = members
            .OrderByDescending(static member => member.Requests)
            .Select(member => new EndpointPart(member.Area ?? (kind == AnalyticsRouteStat.SummarizedKind ? "All areas" : AreaWithoutName), null, null, member.Requests, member.Errors))
            .ToArray();
        (string Name, string? Hint) text = kind switch
        {
            AnalyticsRouteStat.NotRecordedKind => (NotRecordedLabel(from), from is { } date
                ? $"Before {SwitchTime(date)} requests were counted by area only, so their endpoint cannot be named afterwards. This row leaves the list once the selected range starts after that time."
                : "A server that does not record endpoint names yet counted these requests by area only. Their names appear once every server runs the current version."),
            AnalyticsRouteStat.UnknownAddressKind => ("Unknown address", "Requests to an address that matches no API route, such as a mistyped path or a scanner."),
            AnalyticsRouteStat.UnsupportedMethodKind => ("Unsupported method", "Requests that used an HTTP method the address does not accept."),
            AnalyticsRouteStat.SummarizedKind => ("Summarized for this database", "In this period the project had too many active databases to keep each endpoint per database, so this database shows its requests per area. The project view keeps every endpoint."),
            AnalyticsRouteStat.RetiredKind => ("Endpoint from another server version", "A server running a different version counted an endpoint this version does not serve. Its name shows again once every server runs the same version."),
            var other => (other, null),
        };
        return new EndpointRow(kind, text.Name, null, null, null, requests, errors, p95, avg, samples, bytesOut, text.Hint,
            kind is AnalyticsRouteStat.NotRecordedKind or AnalyticsRouteStat.SummarizedKind ? parts : []);
    }

    private static AnalyticsRouteStat FromGroup(AnalyticsEndpointStat group) => new(
        AnalyticsRouteStat.NotRecordedKind,
        "Not recorded",
        null,
        null,
        AreaOf(group.EndpointGroup),
        group.EndpointGroup,
        group.Requests,
        group.Errors,
        group.P95Ms,
        group.AvgMs ?? 0,
        group.LatencySamples ?? 0,
        group.BytesOut);

    private static string? AreaOf(string group) => group switch
    {
        "other" => null,
        "keys" => "API keys",
        "aggregate" => "Aggregations",
        { Length: > 0 } named => char.ToUpperInvariant(named[0]) + named[1..],
        _ => null,
    };
}
