using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

internal sealed partial class OpenApiDocumentCache(
    EndpointOptions options,
    EndpointDataSource routes,
    TimeProvider timeProvider,
    ILogger<OpenApiDocumentCache> logger)
{
    private readonly Lock gate = new();
    private Task<byte[]>? cached;

    public async ValueTask<byte[]> GetBytesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var provider = services.GetRequiredKeyedService<IOpenApiDocumentProvider>(options.Version.ToLowerInvariant());
        Task<byte[]> pending;
        lock (gate)
        {
            pending = cached ??= Task.Run(() => LoadAsync(provider), CancellationToken.None);
        }

        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            lock (gate)
            {
                if (ReferenceEquals(cached, pending))
                {
                    cached = null;
                }
            }

            throw;
        }
    }

    private async Task<byte[]> LoadAsync(IOpenApiDocumentProvider provider)
    {
        var startedAt = timeProvider.GetTimestamp();
        var name = $"openapi-{Fingerprint()}.json";
        var published = Path.Combine(AppContext.BaseDirectory, name);
        var found = File.Exists(published);
        var bytes = found
            ? await File.ReadAllBytesAsync(published, CancellationToken.None).ConfigureAwait(false)
            : await BuildAsync(provider).ConfigureAwait(false);
        var elapsedMs = (long)timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
        if (found)
        {
            LogRead(logger, name, elapsedMs);
        }
        else
        {
            LogBuilt(logger, name, elapsedMs);
        }

        return bytes;
    }

    private string Fingerprint()
    {
        var text = new StringBuilder();
        text.Append(TerraScaleOpenApi.NormalizeOrigin(options.PublicUrl)).Append('\n').Append(options.ServerUrl).Append('\n');
        foreach (var name in Directory.GetFiles(AppContext.BaseDirectory, "TerraScale*.dll").Select(Path.GetFileNameWithoutExtension).Where(static name => !name!.EndsWith(".r2r", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            text.Append(name).Append(' ').Append(Assembly.Load(new AssemblyName(name!)).ManifestModule.ModuleVersionId).Append('\n');
        }

        text.Append(typeof(IOpenApiDocumentProvider).Module.ModuleVersionId).Append(' ').Append(typeof(OpenApiDocument).Module.ModuleVersionId).Append('\n');

        var mapped = routes.Endpoints
            .OfType<RouteEndpoint>()
            .Where(static endpoint => endpoint.Metadata.GetMetadata<EndpointIdentityMetadata>() is not null)
            .Select(static endpoint => $"{string.Join(',', endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])} {endpoint.RoutePattern.RawText}");
        foreach (var route in mapped.Order(StringComparer.Ordinal))
        {
            text.Append(route).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static async Task<byte[]> BuildAsync(IOpenApiDocumentProvider provider)
    {
        var document = await provider.GetOpenApiDocumentAsync(CancellationToken.None).ConfigureAwait(false);
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        document.SerializeAs(OpenApiSpecVersion.OpenApi3_1, new OpenApiJsonWriter(text));
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    [LoggerMessage(EventId = 7911, Level = LogLevel.Information, Message = "The OpenAPI document was read from {File} in {ElapsedMs} ms")]
    private static partial void LogRead(ILogger logger, string file, long elapsedMs);

    [LoggerMessage(EventId = 7912, Level = LogLevel.Information, Message = "The OpenAPI document was built in {ElapsedMs} ms because the server has no {File}")]
    private static partial void LogBuilt(ILogger logger, string file, long elapsedMs);
}
