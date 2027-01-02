using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed record SignedFilePayload(string ProjectId, string OwnerId, string BucketId, string BucketName, string Key, long ExpiresAt, bool Inline);

public sealed record SignedFileLink(string Url, DateTimeOffset ExpiresAt);

public sealed record SignedFileValid(SignedFilePayload Payload);

public sealed record SignedFileInvalid(string Code, string Message);

public readonly union SignedFileVerification(SignedFileValid, SignedFileInvalid);

public sealed class SignedFileUrls(ServerConfig config, TimeProvider time)
{
    public const string RoutePrefix = "/files/signed/";
    public const int DefaultExpiresSeconds = 3600;
    public const int MaxExpiresSeconds = 7 * 24 * 3600;
    public const int MaxTokenLength = 4096;

    private readonly byte[] signingKey = HMACSHA256.HashData(config.MasterKey, "terrascale:file-signed-url:v1"u8);

    public SignedFileLink Mint(string projectId, string ownerId, FileBucketRecord bucket, string key, TimeSpan expiresIn, bool inline)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        var seconds = Math.Clamp((long)Math.Ceiling(expiresIn.TotalSeconds), 1, MaxExpiresSeconds);
        var expiresAt = time.GetUtcNow().AddSeconds(seconds);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("p", projectId);
            writer.WriteString("o", ownerId);
            writer.WriteString("bid", bucket.Id);
            writer.WriteString("b", bucket.Name);
            writer.WriteString("k", key);
            writer.WriteNumber("e", expiresAt.ToUnixTimeSeconds());
            if (inline)
            {
                writer.WriteBoolean("i", true);
            }

            writer.WriteEndObject();
        }

        var payloadPart = Base64UrlEncode(buffer.WrittenSpan);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(payloadPart), mac);
        var token = string.Concat(payloadPart, ".", Base64UrlEncode(mac));
        var baseUrl = config.PublicUrl.TrimEnd('/');
        return new SignedFileLink($"{baseUrl}{RoutePrefix}{token}", expiresAt);
    }

    public SignedFileVerification Verify(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot != token.LastIndexOf('.'))
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        var payloadPart = token[..dot];
        var sigPart = token[(dot + 1)..];
        if (!TryBase64UrlDecode(sigPart, out var givenMac) || givenMac.Length != 32)
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        Span<byte> expectedMac = stackalloc byte[32];
        HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(payloadPart), expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(givenMac, expectedMac))
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        if (!TryBase64UrlDecode(payloadPart, out var payloadBytes))
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        SignedFilePayload? payload;
        try
        {
            payload = Parse(payloadBytes);
        }
        catch (JsonException)
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        if (payload is null || string.IsNullOrEmpty(payload.ProjectId) || string.IsNullOrEmpty(payload.BucketId)
            || string.IsNullOrEmpty(payload.BucketName) || string.IsNullOrEmpty(payload.Key))
        {
            return new SignedFileInvalid("invalid_signature", "The signed file link is not valid.");
        }

        if (payload.ExpiresAt <= time.GetUtcNow().ToUnixTimeSeconds())
        {
            return new SignedFileInvalid("link_expired", "The signed file link has expired.");
        }

        return new SignedFileValid(payload);
    }

    private static SignedFilePayload? Parse(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 4 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        string? projectId = null;
        string? ownerId = null;
        string? bucketId = null;
        string? bucketName = null;
        string? key = null;
        long expiresAt = 0;
        var inline = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                return null;
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                return null;
            }

            switch (name)
            {
                case "p" when reader.TokenType == JsonTokenType.String:
                    projectId = reader.GetString();
                    break;
                case "o" when reader.TokenType == JsonTokenType.String:
                    ownerId = reader.GetString();
                    break;
                case "bid" when reader.TokenType == JsonTokenType.String:
                    bucketId = reader.GetString();
                    break;
                case "b" when reader.TokenType == JsonTokenType.String:
                    bucketName = reader.GetString();
                    break;
                case "k" when reader.TokenType == JsonTokenType.String:
                    key = reader.GetString();
                    break;
                case "e" when reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var exp):
                    expiresAt = exp;
                    break;
                case "i" when reader.TokenType is JsonTokenType.True or JsonTokenType.False:
                    inline = reader.GetBoolean();
                    break;
                default:
                    return null;
            }
        }

        return new SignedFilePayload(projectId ?? string.Empty, ownerId ?? string.Empty, bucketId ?? string.Empty, bucketName ?? string.Empty, key ?? string.Empty, expiresAt, inline);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string text, out byte[] bytes)
    {
        bytes = [];
        foreach (var ch in text)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        var padded = text.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - (padded.Length % 4)) % 4);
        var buffer = new byte[(padded.Length * 3) / 4];
        if (!Convert.TryFromBase64String(padded, buffer, out var written))
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }
}

public sealed class GetSignedObjectEndpoint(
    SignedFileUrls signedUrls,
    FileCatalogStore catalog,
    FileObjectService files,
    ReplicatedBlobSync blobSync,
    MetricsAggregator metrics,
    ServerConfig server) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/files/signed/{token}");
        AllowAnonymous();
        Tags("Files");
        Summary("Download signed file");
        Description("Streams an object referenced by a time-limited HMAC-signed link created by a function.");
        Produces(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var token = HttpContext.Request.RouteValues["token"] as string;
        var verified = signedUrls.Verify(token);
        if (verified is not SignedFileValid valid)
        {
            return verified switch
            {
                SignedFileInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, invalid.Code, invalid.Message),
                SignedFileValid => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invalid_signature", "The signed file link is not valid."),
            };
        }

        var payload = valid.Payload;
        if (FileCatalogStore.IsInternalBucket(payload.BucketName) || FileCatalogStore.IsTenantBucket(payload.BucketName))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", "The file was not found.");
        }

        var watch = Stopwatch.StartNew();
        var bucket = await catalog.GetBucketByNameAsync(payload.ProjectId, payload.BucketName, cancellationToken);
        if (bucket is not FileBucketRecord foundBucket || !string.Equals(foundBucket.Id, payload.BucketId, StringComparison.Ordinal))
        {
            return bucket is FileCatalogStorageError
                ? RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "File storage could not answer right now.")
                : RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", "The file was not found.");
        }

        var found = await catalog.GetObjectByNameAsync(payload.ProjectId, payload.BucketName, payload.Key, cancellationToken);
        if (found is not FileObjectRecord obj)
        {
            return found is FileCatalogStorageError
                ? RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "File storage could not answer right now.")
                : RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", "The file was not found.");
        }

        var opened = await files.OpenReadStreamAsync(obj, null, cancellationToken);
        if (opened is FileBlobNotFound)
        {
            switch (await blobSync.FetchForReadAsync(obj, cancellationToken))
            {
                case BlobFetched:
                    opened = await files.OpenReadStreamAsync(obj, null, cancellationToken);
                    break;
                case BlobFetchPending pending:
                    HttpContext.Response.Headers.RetryAfter = pending.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "object_storage_unavailable", "The file is being copied from another region; retry shortly.");
                case BlobFetchFailed:
                    return RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", "The file could not be read.");
            }
        }

        if (opened is not FileDownloadStream download)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", "The file could not be read.");
        }

        var info = obj.ToObjectInfo();
        var contentType = ObjectContentTypes.Normalize(obj.ContentType);
        metrics.Record(payload.ProjectId, null, EndpointGroups.Files, EndpointGroups.Files, server.Region, 200, (long)watch.Elapsed.TotalMicroseconds, 0, obj.SizeBytes, 0, 0, 1, payload.OwnerId);
        return new StreamingObjectResult(download, info, contentType, payload.Inline);
    }
}
