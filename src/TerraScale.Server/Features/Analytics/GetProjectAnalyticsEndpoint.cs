using System.ComponentModel;
using System.Globalization;
using System.IO.Pipelines;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public readonly union ProjectAnalyticsResult(
    ProjectAnalyticsResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed record AnalyticsQueryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null,
    [property: Description("Limit analytics to one database by name.")] string? Database = null);

public sealed record MetricsSummaryRequest(
    [property: Description(AnalyticsQuery.RangeDescription)] string? Range = null);

public sealed class GetProjectAnalyticsEndpoint(RequestAuth auth, AnalyticsCluster? store = null)
    : Endpoint<AnalyticsQueryRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/analytics");
        Alias("/analytics");
        AuthenticateInHandler();
        Tags("Analytics");
        Summary("Get project analytics");
        Description("Returns request totals, a time series and a per-endpoint breakdown for range 1h, 24h, 7d or 30d, optionally for one database. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ProjectAnalyticsResponse>(StatusCodes.Status200OK);
        Produces<ApiErrorBody>(StatusCodes.Status400BadRequest);
        Produces<ApiErrorBody>(StatusCodes.Status401Unauthorized);
        Produces<ApiErrorBody>(StatusCodes.Status403Forbidden);
        Produces<ApiErrorBody>(StatusCodes.Status404NotFound);
        Produces<ApiErrorBody>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiErrorBody>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(AnalyticsQueryRequest request, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Analytics");
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var range = AnalyticsQuery.Normalize(request.Range);
        var database = AnalyticsQuery.Normalize(request.Database);
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => ToResult(DatabaseAccessResults.From(denied)),
            AuthorizedProjectAccess granted => await QueryAsync(store, granted.Project.Id, range, database, cancellationToken),
        };
    }

    private static IResult ToResult(DatabaseAccessFailure failure) => failure switch
    {
        ApiUnauthorized unauthorized => unauthorized,
        ApiForbidden forbidden => forbidden,
        ApiNotFound notFound => notFound,
        ApiInternalError error => error,
    };

    private static async ValueTask<IResult> QueryAsync(
        AnalyticsCluster store,
        string projectId,
        string? range,
        string? database,
        CancellationToken cancellationToken)
    {
        if (database is not null && !Identifiers.IsValidName(database))
        {
            return new ApiBadRequest("database must match ^[a-z][a-z0-9_]{0,62}$.", "invalid_database");
        }

        var outcome = await store.QueryAnalyticsJsonAsync(projectId, range, database, cancellationToken);
        return outcome switch
        {
            CachedAnalyticsJson cached => cached.GetOrCreateResult(static payload => new CachedAnalyticsJsonResult(payload)),
            AnalyticsInvalidRange invalid => new ApiBadRequest(invalid.Message, "invalid_range"),
            AnalyticsStorageFailure failure => new ApiInternalError(failure.Message, "storage_error"),
        };
    }

    private sealed class CachedAnalyticsJsonResult(CachedAnalyticsJson payload) : IResult
    {
        private const string JsonContentType = "application/json; charset=utf-8";

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var response = httpContext.Response;
            response.ContentType = JsonContentType;
            if (AcceptsGzip(httpContext.Request) && payload.GzipBytes is { } gzipBytes)
            {
                response.Headers.ContentEncoding = "gzip";
                AppendVaryAcceptEncoding(response.Headers);
                response.ContentLength = gzipBytes.Length;
                var gzipFlush = response.BodyWriter.WriteAsync(gzipBytes, httpContext.RequestAborted);
                return gzipFlush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(gzipFlush);
            }

            var rawUtf8 = payload.RawUtf8;
            response.ContentLength = rawUtf8.Length;
            var rawFlush = response.BodyWriter.WriteAsync(rawUtf8, httpContext.RequestAborted);
            return rawFlush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(rawFlush);
        }

        private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) =>
            await flush.ConfigureAwait(false);

        private static bool AcceptsGzip(HttpRequest request)
        {
            if (HttpMethods.IsHead(request.Method))
            {
                return false;
            }

            var acceptEncoding = request.Headers.AcceptEncoding;
            if (acceptEncoding.Count == 0)
            {
                return false;
            }

            if (acceptEncoding.Count == 1 && acceptEncoding[0] is { } single && !single.Contains(';', StringComparison.Ordinal))
            {
                return AcceptsSimpleGzip(single.AsSpan());
            }

            double gzipWeight = -1;
            double wildcardWeight = -1;
            for (var i = 0; i < acceptEncoding.Count; i++)
            {
                if (acceptEncoding[i] is { Length: > 0 } raw)
                {
                    ParseGzipAcceptEncoding(raw.AsSpan(), ref gzipWeight, ref wildcardWeight);
                }
            }

            var effective = gzipWeight >= 0 ? gzipWeight : wildcardWeight;
            return effective > 0;
        }

        private static bool AcceptsSimpleGzip(ReadOnlySpan<char> header)
        {
            while (!header.IsEmpty)
            {
                var comma = header.IndexOf(',');
                var token = (comma < 0 ? header : header[..comma]).Trim();
                header = comma < 0 ? ReadOnlySpan<char>.Empty : header[(comma + 1)..];
                if (token.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                    || token.Equals("*", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ParseGzipAcceptEncoding(ReadOnlySpan<char> header, ref double gzipWeight, ref double wildcardWeight)
        {
            while (!header.IsEmpty)
            {
                var comma = header.IndexOf(',');
                var entry = (comma < 0 ? header : header[..comma]).Trim();
                header = comma < 0 ? ReadOnlySpan<char>.Empty : header[(comma + 1)..];
                if (entry.IsEmpty)
                {
                    continue;
                }

                var semicolon = entry.IndexOf(';');
                var coding = (semicolon < 0 ? entry : entry[..semicolon]).Trim();
                var weight = semicolon < 0 ? 1.0 : ParseQuality(entry[(semicolon + 1)..]);
                if (weight < 0)
                {
                    continue;
                }

                if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
                {
                    gzipWeight = Math.Max(gzipWeight, weight);
                }
                else if (coding.Equals("*", StringComparison.Ordinal))
                {
                    wildcardWeight = Math.Max(wildcardWeight, weight);
                }
            }
        }

        private static double ParseQuality(ReadOnlySpan<char> parameters)
        {
            while (!parameters.IsEmpty)
            {
                var semicolon = parameters.IndexOf(';');
                var part = (semicolon < 0 ? parameters : parameters[..semicolon]).Trim();
                parameters = semicolon < 0 ? ReadOnlySpan<char>.Empty : parameters[(semicolon + 1)..];
                if (part.Length > 2 && (part[0] is 'q' or 'Q') && part[1] == '=')
                {
                    return double.TryParse(part[2..].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                        && parsed is >= 0 and <= 1
                            ? parsed
                            : -1;
                }
            }

            return 1.0;
        }

        private static void AppendVaryAcceptEncoding(IHeaderDictionary headers)
        {
            var vary = headers.Vary;
            for (var i = 0; i < vary.Count; i++)
            {
                if (vary[i] is { } existing && existing.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            headers.AppendCommaSeparatedValues("Vary", "Accept-Encoding");
        }
    }
}

public static class AnalyticsQuery
{
    public const string RangeDescription = "Time window: 1h (default), 24h, 7d or 30d.";

    public static string? Normalize(string? value) => value is { Length: > 0 } ? value.Trim() : null;
}
