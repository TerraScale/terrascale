namespace TerraScale.Sdk;

public abstract class DownloadedContent : IDisposable, IAsyncDisposable
{
    private readonly HttpResponseMessage _response;

    private protected DownloadedContent(HttpResponseMessage response, Stream content)
    {
        _response = response;
        Content = content;
        ContentType = response.Content.Headers.ContentType?.ToString();
        ContentLength = response.Content.Headers.ContentLength;
        FileName = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
    }

    public Stream Content { get; }

    public string? ContentType { get; }

    public long? ContentLength { get; }

    public string? FileName { get; }

    public async Task<byte[]> ReadAllBytesAsync(CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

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

    private protected static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}

public sealed class DownloadedObject : DownloadedContent
{
    internal DownloadedObject(HttpResponseMessage response, Stream content, string key)
        : base(response, content)
    {
        Key = key;
        ETag = response.Headers.ETag?.Tag ?? Header(response, "ETag");
        LastModified = response.Content.Headers.LastModified;
        Sha256 = Header(response, ObjectHeaders.Sha256);
        NotModified = response.StatusCode == System.Net.HttpStatusCode.NotModified;
        IsPartial = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        ContentRange = response.Content.Headers.ContentRange;
    }

    public string Key { get; }

    public string? ETag { get; }

    public DateTimeOffset? LastModified { get; }

    public string? Sha256 { get; }

    public bool NotModified { get; }

    public bool IsPartial { get; }

    public System.Net.Http.Headers.ContentRangeHeaderValue? ContentRange { get; }
}

public sealed class DownloadedBackup : DownloadedContent
{
    public const string Sha256HeaderName = "X-TerraScale-Sha256";

    internal DownloadedBackup(HttpResponseMessage response, Stream content, string backupId)
        : base(response, content)
    {
        BackupId = backupId;
        Sha256 = Header(response, Sha256HeaderName);
    }

    public string BackupId { get; }

    public string? Sha256 { get; }
}
