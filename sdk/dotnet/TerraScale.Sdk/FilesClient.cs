using System.Net;
using System.Net.Http.Headers;

namespace TerraScale.Sdk;

public readonly record struct BucketNotFound(string Message);

public readonly record struct BucketNameTaken(string Message);

public readonly record struct ObjectNotFound(string Message);

public readonly record struct InvalidObjectKey(string Message);

public readonly union ListBucketsOutcome(
    IReadOnlyList<BucketInfo>,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListBucketsOutcome>
{
    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union CreateBucketOutcome(
    BucketInfo,
    ValidationFailed,
    BucketNameTaken,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<CreateBucketOutcome>
{
    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "conflict" => new BucketNameTaken(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DeleteBucketOutcome(
    DeletedResponse,
    BucketNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DeleteBucketOutcome>
{
    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "bucket_not_found" => new BucketNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union ListObjectsOutcome(
    IReadOnlyList<ObjectInfo>,
    BucketNotFound,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListObjectsOutcome>
{
    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "bucket_not_found" => new BucketNotFound(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union UploadObjectOutcome(
    ObjectInfo,
    BucketNotFound,
    InvalidObjectKey,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<UploadObjectOutcome>
{
    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "bucket_not_found" => new BucketNotFound(error.Message),
        "invalid_key" => new InvalidObjectKey(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DownloadObjectOutcome(
    DownloadedObject,
    BucketNotFound,
    ObjectNotFound,
    InvalidObjectKey,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DownloadObjectOutcome>
{
    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "bucket_not_found" => new BucketNotFound(error.Message),
        "object_not_found" => new ObjectNotFound(error.Message),
        "invalid_key" => new InvalidObjectKey(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union DeleteObjectOutcome(
    DeletedResponse,
    BucketNotFound,
    ObjectNotFound,
    InvalidObjectKey,
    ProjectNotFound,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<DeleteObjectOutcome>
{
    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "bucket_not_found" => new BucketNotFound(error.Message),
        "object_not_found" => new ObjectNotFound(error.Message),
        "invalid_key" => new InvalidObjectKey(error.Message),
        "project_not_found" => new ProjectNotFound(error.Message),
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class FilesClient
{
    private const string DefaultContentType = "application/octet-stream";

    private readonly SdkTransport _transport;
    private readonly string _projectPath;

    internal FilesClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        ProjectId = projectId;
        _projectPath = $"projects/{SdkPath.Segment(projectId)}";
    }

    public string ProjectId { get; }

    public Task<ListBucketsOutcome> ListBucketsAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<BucketListResponse, ListBucketsOutcome>(
            HttpMethod.Get,
            $"{_projectPath}/buckets",
            null,
            SdkJsonContext.Default.BucketListResponse,
            static body => body.Items,
            cancellationToken);

    public Task<CreateBucketOutcome> CreateBucketAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<BucketInfo, CreateBucketOutcome>(
            HttpMethod.Post,
            $"{_projectPath}/buckets",
            SdkTransport.Json(new CreateBucketRequest(name), SdkJsonContext.Default.CreateBucketRequest),
            SdkJsonContext.Default.BucketInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteBucketOutcome> DeleteBucketAsync(string bucket, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DeletedResponse, DeleteBucketOutcome>(
            HttpMethod.Delete,
            BucketPath(bucket),
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<ListObjectsOutcome> ListObjectsAsync(
        string bucket,
        string? prefix = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ObjectListResponse, ListObjectsOutcome>(
            HttpMethod.Get,
            prefix is { Length: > 0 } filter
                ? $"{BucketPath(bucket)}/objects?prefix={Uri.EscapeDataString(filter)}"
                : $"{BucketPath(bucket)}/objects",
            null,
            SdkJsonContext.Default.ObjectListResponse,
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
        _transport.SendDownloadAsync<DownloadObjectOutcome>(
            ObjectPath(bucket, key),
            key,
            static download => download,
            cancellationToken);

    public Task<DeleteObjectOutcome> DeleteObjectAsync(string bucket, string key, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DeletedResponse, DeleteObjectOutcome>(
            HttpMethod.Delete,
            ObjectPath(bucket, key),
            null,
            SdkJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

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
            SdkJsonContext.Default.ObjectInfo,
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
