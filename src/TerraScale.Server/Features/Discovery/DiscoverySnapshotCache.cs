using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace TerraScale.Server.Features.Discovery;

public sealed class DiscoverySnapshotCache
{
    private readonly ServerConfig _config;
    private readonly PeerDiscovery _discovery;
    private readonly string _initialPublicUrl;
    private readonly DiscoveryEndpoints _endpoints;
    private readonly DiscoveryCapabilities _capabilities;
    private readonly FleetKeyAccess? _fleet;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Lock _gate = new();
    private CachedSnapshot? _snapshot;

    public DiscoverySnapshotCache(
        ServerConfig config,
        PeerDiscovery discovery,
        IServiceProvider services,
        IOptions<JsonOptions>? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(services);
        _config = config;
        _discovery = discovery;
        _initialPublicUrl = config.PublicUrl;
        _endpoints = BuildEndpoints(config.PublicUrl);
        _capabilities = CapabilityReport.Build(config, services);
        _fleet = services.GetService<FleetKeyAccess>();
        _jsonOptions = jsonOptions?.Value.SerializerOptions ?? ServerJson.Options;
    }

    public IResult GetDiscoveryResult()
    {
        var version = _discovery.Version;
        var publicUrl = _config.PublicUrl;
        var tenantLimits = _fleet?.TenantLimits ?? true;
        var appScopes = _fleet?.AppScopes ?? true;
        var cached = Volatile.Read(ref _snapshot);
        if (cached is not null
            && cached.Version == version
            && cached.TenantLimits == tenantLimits && cached.AppScopes == appScopes
            && string.Equals(cached.PublicUrl, publicUrl, StringComparison.Ordinal))
        {
            return cached.Result;
        }

        lock (_gate)
        {
            version = _discovery.Version;
            publicUrl = _config.PublicUrl;
            cached = _snapshot;
            if (cached is not null
                && cached.Version == version
                && cached.TenantLimits == tenantLimits && cached.AppScopes == appScopes
                && string.Equals(cached.PublicUrl, publicUrl, StringComparison.Ordinal))
            {
                return cached.Result;
            }

            var endpoints = string.Equals(publicUrl, _initialPublicUrl, StringComparison.Ordinal)
                ? _endpoints
                : BuildEndpoints(publicUrl);
            var document = new DiscoveryDocument(
                "terrascale",
                _config.Region,
                string.Empty,
                publicUrl,
                LiveRegions.Snapshot(_config, _discovery),
                endpoints,
                _capabilities with { Keys = new KeyAccessCapability(tenantLimits) { AppScopes = appScopes } },
                []);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, _jsonOptions);
            var built = new CachedSnapshot(version, tenantLimits, appScopes, publicUrl, new PreSerializedJsonResult(bytes));
            Volatile.Write(ref _snapshot, built);
            return built.Result;
        }
    }

    private static DiscoveryEndpoints BuildEndpoints(string publicUrl) => new(
        $"{publicUrl}/auth",
        $"{publicUrl}/oauth",
        $"{publicUrl}/.well-known/openid-configuration",
        $"{publicUrl}/.well-known/jwks.json",
        $"{publicUrl}/projects",
        $"{publicUrl}/billing",
        $"{publicUrl}/discovery",
        $"{publicUrl}/regions",
        $"{publicUrl}/api/docs",
        $"{publicUrl}/openapi/terrascale.json");

    private sealed record CachedSnapshot(long Version, bool TenantLimits, bool AppScopes, string PublicUrl, PreSerializedJsonResult Result);

    private sealed class PreSerializedJsonResult(byte[] utf8Json) : IResult
    {
        private const string JsonContentType = "application/json; charset=utf-8";

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            var response = httpContext.Response;
            ReadCacheHeaders.ApplyNoStore(response);
            response.ContentType = JsonContentType;
            response.ContentLength = utf8Json.Length;
            var flush = response.BodyWriter.WriteAsync(utf8Json, httpContext.RequestAborted);
            return flush.IsCompletedSuccessfully ? Task.CompletedTask : AwaitFlushAsync(flush);
        }

        private static async Task AwaitFlushAsync(ValueTask<FlushResult> flush) =>
            await flush.ConfigureAwait(false);
    }
}
