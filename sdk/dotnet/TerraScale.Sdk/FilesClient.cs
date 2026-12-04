using System.Net;
using System.Net.Http.Headers;

namespace TerraScale.Sdk;

public sealed class FilesClient
{
    private const string DefaultContentType = "application/octet-stream";

    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoHeaders = [];

    private readonly SdkTransport _transport;
    private readonly string _projectPath;

    internal FilesClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        ProjectId = projectId;
        _projectPath = ProjectsClient.ProjectPath(projectId);
    }

    public string ProjectId { get; }

    public Task<ListBucketsOutcome> ListBucketsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<BucketInfo>, ListBucketsOutcome>($"{_projectPath}/buckets", static body => body.Items, cancellationToken);

    public Task<CreateBucketOutcome> CreateBucketAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CreateBucketRequest, BucketInfo, CreateBucketOutcome>(
            HttpMethod.Post,
            $"{_projectPath}/buckets",
            new CreateBucketRequest(name),
            static body => body,
            cancellationToken);

    public Task<DeleteBucketOutcome> DeleteBucketAsync(string bucket, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteBucketOutcome>(BucketPath(bucket), static body => body, cancellationToken);

    public Task<ListObjectsOutcome> ListObjectsAsync(
        string bucket,
        string? prefix = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<ObjectInfo>, ListObjectsOutcome>(
            SdkPath.WithQuery($"{BucketPath(bucket)}/objects", ("prefix", prefix)),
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
        return SendUploadAsync(bucket, key, new CallerStreamContent(content), contentType, cancellationToken);
    }

    public Task<UploadObjectOutcome> UploadAsync(
        string bucket,
        string key,
        ReadOnlyMemory<byte> content,
        string contentType = DefaultContentType,
        CancellationToken cancellationToken = default) =>
        SendUploadAsync(bucket, key, new ReadOnlyMemoryContent(content), contentType, cancellationToken);

    public Task<DownloadObjectOutcome> DownloadAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        _transport.SendStreamAsync<DownloadObjectOutcome>(
            HttpMethod.Get,
            ObjectPath(bucket, key),
            "*/*",
            NoHeaders,
            (response, stream) => new DownloadedObject(response, stream, key),
            cancellationToken);

    public Task<DeleteObjectOutcome> DeleteObjectAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteObjectOutcome>(ObjectPath(bucket, key), static body => body, cancellationToken);

    private Task<UploadObjectOutcome> SendUploadAsync(
        string bucket,
        string key,
        HttpContent content,
        string contentType,
        CancellationToken cancellationToken)
    {
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return _transport.SendJsonAsync<ObjectInfo, UploadObjectOutcome>(
            HttpMethod.Put,
            ObjectPath(bucket, key),
            content,
            SdkJson.TypeInfo<ObjectInfo>(),
            static body => body,
            cancellationToken);
    }

    private string BucketPath(string bucket) => $"{_projectPath}/buckets/{SdkPath.Segment(bucket)}";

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
