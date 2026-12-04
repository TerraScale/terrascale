namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed class S3ObjectReader(Stream content, long length, IDisposable? owner) : IAsyncDisposable
{
    public Stream Content => content;

    public long Length => length;

    public async ValueTask DisposeAsync()
    {
        await content.DisposeAsync();
        owner?.Dispose();
    }
}

public readonly union S3OpenStreamOutcome(S3ObjectReader, S3NotFound, S3Error);

public sealed partial class S3ObjectClient
{
    public async ValueTask<S3OpenStreamOutcome> OpenReadStreamAsync(string key, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (Precheck(key) is { } invalid)
        {
            return invalid;
        }

        var objectKey = _config.ToObjectKey(key);
        if (_local is not null)
        {
            return OpenLocal(_local, key, objectKey, maxBytes);
        }

        S3Exchange? exchange = null;
        try
        {
            exchange = await SendWithRetryAsync(
                () => CreateRequest(HttpMethod.Get, objectKey, string.Empty),
                SigV4Signer.EmptyPayloadSha256,
                cancellationToken);
            var response = exchange.Response;
            if (!response.IsSuccessStatusCode)
            {
                var error = await ReadErrorAsync(response, cancellationToken);
                return IsNotFound(error) ? new S3NotFound(key) : error;
            }

            if (response.Content.Headers.ContentLength is not { } declared)
            {
                return new S3Error(0, S3Error.MalformedResponseCode, "Object storage did not declare a Content-Length.");
            }

            if (declared > maxBytes)
            {
                return S3Error.TooLarge(maxBytes);
            }

            var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            var opened = new S3ObjectReader(body, declared, exchange);
            exchange = null;
            return opened;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Transport(ex);
        }
        finally
        {
            exchange?.Dispose();
        }
    }

    private static S3OpenStreamOutcome OpenLocal(S3LocalBackend local, string key, string objectKey, long maxBytes)
    {
        if (!local.TryResolve(objectKey, out var path, out var reason))
        {
            return S3Error.InvalidKey(reason);
        }

        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, S3Streams.BufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > maxBytes)
            {
                stream.Dispose();
                return S3Error.TooLarge(maxBytes);
            }

            return new S3ObjectReader(stream, stream.Length, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new S3NotFound(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return S3Error.Io(ex.Message);
        }
    }
}
