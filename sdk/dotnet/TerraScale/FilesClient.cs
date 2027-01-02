using System.Net;
using System.Net.Http.Headers;

namespace TerraScale;

public sealed class FilesClient
{
    private const string DefaultContentType = "application/octet-stream";

    private const string BucketsRoot = "buckets";

    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoHeaders = [];

    private readonly SdkTransport _transport;
    private readonly string _bucketsPath;

    internal FilesClient(SdkTransport transport, string? projectId, string? tenantId = null)
    {
        _transport = transport;
        ProjectId = projectId ?? string.Empty;
        var root = tenantId is null ? BucketsRoot : $"tenants/{SdkPath.Segment(tenantId)}/{BucketsRoot}";
        _bucketsPath = ProjectId.Length > 0 ? $"{ProjectsClient.ProjectPath(ProjectId)}/{root}" : root;
    }

    public string ProjectId { get; }

    public FilesClient ForTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        if (tenantId.Length != 32 || !tenantId.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException("Tenant IDs must contain 32 lowercase hexadecimal characters.", nameof(tenantId));
        }

        return new FilesClient(_transport, ProjectId, tenantId);
    }

    public Task<ListBucketsOutcome> ListBucketsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<BucketInfo>, ListBucketsOutcome>(_bucketsPath, SdkWireJsonContext.Default.ItemsResponseBucketInfo, static body => body.Items, cancellationToken);

    public Task<CreateBucketOutcome> CreateBucketAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateBucketRequest, BucketInfo, CreateBucketOutcome>(
            HttpMethod.Post,
            _bucketsPath,
            new CreateBucketRequest(name),
            SdkWireJsonContext.Default.CreateBucketRequest,
            SdkWireJsonContext.Default.BucketInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteBucketOutcome> DeleteBucketAsync(string bucket, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteBucketOutcome>(BucketPath(bucket), SdkWireJsonContext.Default.DeletedResponse, static body => body, cancellationToken);

    public Task<ListObjectsOutcome> ListObjectsAsync(
        string bucket,
        string? prefix = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ObjectInfo>, ListObjectsOutcome>(
            SdkPath.WithQuery($"{BucketPath(bucket)}/objects", ("prefix", prefix)),
            SdkWireJsonContext.Default.ItemsResponseObjectInfo,
            static body => body.Items,
            cancellationToken);

    public Task<UploadObjectOutcome> UploadAsync(
        string bucket,
        string key,
        Stream content,
        string contentType = DefaultContentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return SendUploadAsync(bucket, key, new CallerStreamContent(content), contentType, NoHeaders, cancellationToken);
    }

    public Task<UploadObjectOutcome> UploadAsync(
        string bucket,
        string key,
        ReadOnlyMemory<byte> content,
        string contentType = DefaultContentType,
        CancellationToken cancellationToken = default) =>
        SendUploadAsync(bucket, key, new ReadOnlyMemoryContent(content), contentType, NoHeaders, cancellationToken);

    public Task<DownloadObjectOutcome> DownloadAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        _transport.SendStreamAsync<DownloadObjectOutcome>(
            HttpMethod.Get,
            ObjectPath(bucket, key),
            "*/*",
            NoHeaders,
            (response, stream) => new DownloadedObject(response, stream, key),
            cancellationToken);

    public Task<ListPageOutcome<BucketInfo>> ListBucketsAsync(PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<BucketInfo>, ListPageOutcome<BucketInfo>>(
            ProjectsClient.WithPage(_bucketsPath, page),
            SdkWireJsonContext.Default.ItemsResponseBucketInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<ListPageOutcome<ObjectInfo>> ListObjectsAsync(
        string bucket,
        PageOptions page,
        string? prefix = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ObjectInfo>, ListPageOutcome<ObjectInfo>>(
            ProjectsClient.WithPage($"{BucketPath(bucket)}/objects", page, ("prefix", prefix)),
            SdkWireJsonContext.Default.ItemsResponseObjectInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<UploadObjectOutcome> UploadAsync(
        string bucket,
        string key,
        Stream content,
        UploadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);
        return SendUploadAsync(bucket, key, new CallerStreamContent(content), options.ContentType, UploadHeaders(options), cancellationToken);
    }

    public Task<UploadObjectOutcome> UploadAsync(
        string bucket,
        string key,
        ReadOnlyMemory<byte> content,
        UploadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return SendUploadAsync(bucket, key, new ReadOnlyMemoryContent(content), options.ContentType, UploadHeaders(options), cancellationToken);
    }

    public Task<DownloadObjectOutcome> DownloadAsync(
        string bucket,
        string key,
        DownloadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var headers = new List<KeyValuePair<string, string>>(3);
        if (options.IfMatch is { Length: > 0 } expected)
        {
            headers.Add(new(ObjectHeaders.IfMatch, expected));
        }
        if (options.IfNoneMatch is { Length: > 0 } etag)
        {
            headers.Add(new(ObjectHeaders.IfNoneMatch, etag));
        }
        if (options.Range is { } range)
        {
            headers.Add(new(ObjectHeaders.Range, range.ToString()));
        }
        return _transport.SendStreamAsync<DownloadObjectOutcome>(
            HttpMethod.Get,
            SdkPath.WithQuery(ObjectPath(bucket, key), ("disposition", options.Inline ? ObjectHeaders.InlineDisposition : null)),
            "*/*",
            headers,
            (response, stream) => new DownloadedObject(response, stream, key),
            allowNotModified: true,
            cancellationToken);
    }

    public Task<HeadObjectOutcome> HeadObjectAsync(
        string bucket,
        string key,
        string? ifNoneMatch = null,
        CancellationToken cancellationToken = default) =>
        HeadAsync(bucket, key, ifNoneMatch is { Length: > 0 } etag ? [new(ObjectHeaders.IfNoneMatch, etag)] : NoHeaders, cancellationToken);

    public Task<HeadObjectOutcome> HeadObjectIfMatchAsync(string bucket, string key, string etag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(etag);
        return HeadAsync(bucket, key, [new(ObjectHeaders.IfMatch, etag)], cancellationToken);
    }

    public Task<CreateFileLinkOutcome> CreateDownloadLinkAsync(string bucket, string key, TimeSpan? expiresIn = null, CancellationToken cancellationToken = default) =>
        CreateLinkAsync(bucket, new CreateFileLinkRequest("GET", key, Seconds(expiresIn)), cancellationToken);

    public Task<CreateFileLinkOutcome> CreateUploadLinkAsync(string bucket, string key, UploadLinkOptions? options = null, CancellationToken cancellationToken = default) =>
        CreateLinkAsync(
            bucket,
            new CreateFileLinkRequest("PUT", key, Seconds(options?.ExpiresIn), options?.ContentType, options?.MaxBytes, options?.CreateOnly),
            cancellationToken);

    public Task<UploadObjectOutcome> CopyAsync(string bucket, string sourceKey, string key, CopyObjectOptions? options = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CopyObjectRequest, ObjectInfo, UploadObjectOutcome>(
            HttpMethod.Post,
            $"{BucketPath(bucket)}/copy",
            new CopyObjectRequest(
                sourceKey, key, options?.SourceBucket, options?.IfMatch, options?.CreateOnly is true ? ObjectHeaders.AnyETag : null, options?.TargetIfMatch),
            SdkWireJsonContext.Default.CopyObjectRequest,
            SdkWireJsonContext.Default.ObjectInfo,
            static body => body,
            cancellationToken);

    private Task<CreateFileLinkOutcome> CreateLinkAsync(string bucket, CreateFileLinkRequest request, CancellationToken cancellationToken) =>
        _transport.SendBodyAsync<CreateFileLinkRequest, FileLink, CreateFileLinkOutcome>(
            HttpMethod.Post,
            $"{BucketPath(bucket)}/links",
            request,
            SdkWireJsonContext.Default.CreateFileLinkRequest,
            SdkWireJsonContext.Default.FileLink,
            static body => body,
            cancellationToken);

    private static int? Seconds(TimeSpan? lifetime) => lifetime is { } value ? (int)Math.Ceiling(value.TotalSeconds) : null;

    private Task<HeadObjectOutcome> HeadAsync(
        string bucket, string key, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
    {
        return _transport.SendHeadAsync<HeadObjectOutcome>(
            ObjectPath(bucket, key),
            headers,
            response => new ObjectHead(
                key,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified,
                response.Content.Headers.ContentLength,
                response.Content.Headers.ContentType?.ToString(),
                response.Headers.TryGetValues(ObjectHeaders.Sha256, out var sha) ? sha.FirstOrDefault() : null,
                response.Content.Headers.ContentDisposition?.ToString(),
                response.StatusCode == HttpStatusCode.NotModified),
            cancellationToken);
    }

    public Task<DeleteObjectOutcome> DeleteObjectAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteObjectOutcome>(ObjectPath(bucket, key), SdkWireJsonContext.Default.DeletedResponse, static body => body, cancellationToken);

    private Task<UploadObjectOutcome> SendUploadAsync(
        string bucket,
        string key,
        HttpContent content,
        string contentType,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType))
        {
            content.Dispose();
            return Task.FromResult<UploadObjectOutcome>(
                (ApiFailure)new ValidationFailed(ApiErrorCodes.ValidationError, $"'{contentType}' is not a valid content type."));
        }
        content.Headers.ContentType = mediaType;
        return _transport.SendJsonAsync<ObjectInfo, UploadObjectOutcome>(
            HttpMethod.Put,
            ObjectPath(bucket, key),
            content,
            headers,
            SdkWireJsonContext.Default.ObjectInfo,
            static body => body,
            cancellationToken);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> UploadHeaders(UploadOptions options) =>
        options.CreateOnly ? [new(ObjectHeaders.IfNoneMatch, ObjectHeaders.AnyETag)]
        : options.IfMatch is { Length: > 0 } etag ? [new(ObjectHeaders.IfMatch, etag)]
        : NoHeaders;

    private string BucketPath(string bucket) => $"{_bucketsPath}/{SdkPath.Segment(bucket)}";

    private string ObjectPath(string bucket, string key) => $"{BucketPath(bucket)}/objects/{SdkPath.Key(key)}";

    private sealed class CallerStreamContent(Stream source) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            source.CopyToAsync(stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            source.CopyToAsync(stream, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            if (source.CanSeek)
            {
                length = source.Length - source.Position;
                return true;
            }
            length = 0;
            return false;
        }
    }
}
