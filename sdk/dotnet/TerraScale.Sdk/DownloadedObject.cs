namespace TerraScale.Sdk;

public sealed class DownloadedObject : IDisposable, IAsyncDisposable
{
    private readonly HttpResponseMessage _response;

    internal DownloadedObject(HttpResponseMessage response, Stream content, string key, string? contentType, long? contentLength)
    {
        _response = response;
        Content = content;
        Key = key;
        ContentType = contentType;
        ContentLength = contentLength;
    }

    public Stream Content { get; }

    public string Key { get; }

    public string? ContentType { get; }

    public long? ContentLength { get; }

    public void Dispose()
    {
        Content.Dispose();
        _response.Dispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
        GC.SuppressFinalize(this);
    }
}
