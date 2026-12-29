using System.Net.Http.Headers;

namespace TerraScale.Storage;

public sealed class ObjectStoreClient : IDisposable
{
    private readonly StorageConfig _config;
    private readonly ObjectBackend? _backend;
    private readonly ObjectUploadBudget? _uploads;

    public ObjectStoreClient(StorageConfig config, TimeProvider timeProvider, ObjectUploadBudget? uploads = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _config = config;
        _uploads = uploads;
        _backend = config.Mode switch
        {
            StorageBackendMode.RemoteS3 => new RemoteS3Backend(config, timeProvider, uploads),
            StorageBackendMode.LocalDisk => new LocalDiskBackend(config, timeProvider),
            StorageBackendMode.Disabled => null,
            _ => throw new ArgumentOutOfRangeException(nameof(config), config.Mode, "Unsupported storage backend mode."),
        };
    }

    public StorageBackendMode Mode => _config.Mode;

    public bool IsEnabled => _backend is not null;

    public LatencySnapshot? OperationLatency => _backend is RemoteS3Backend remote ? remote.OperationLatency : null;

    public StorageConfig Config => _config;

    public bool TryGetRecentHealthy(TimeSpan maxAge, out DateTimeOffset checkedAt, out double latencyMs)
    {
        if (_backend is not null)
        {
            return _backend.TryGetRecentHealthy(maxAge, out checkedAt, out latencyMs);
        }

        checkedAt = default;
        latencyMs = 0;
        return false;
    }

    public ObjectUploadUsage? Uploads => _uploads?.Usage;

    public StorageError? RefuseBackgroundUpload(long expectedBytes)
    {
        if (_config.Mode != StorageBackendMode.RemoteS3 || _uploads is not { } uploads)
        {
            return null;
        }

        var admission = uploads.Admit(ObjectUploadClass.Background, expectedBytes);
        return admission switch
        {
            ObjectUploadLease lease => Unused(lease),
            StorageError refused => refused,
        };

        static StorageError? Unused(ObjectUploadLease lease)
        {
            lease.Dispose();
            return null;
        }
    }

    public bool TryGetLocalPath(string key, out string localPath)
    {
        localPath = string.Empty;
        if (_backend is not LocalDiskBackend local || ValidateKey(key, out var objectKey) is not null)
        {
            return false;
        }

        return local.TryResolve(objectKey, out localPath, out _, out _, skipSidecar: true);
    }
    public ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        Stream content,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return PreparePut(key, options, out var backend, out var objectKey, out var effective) is { } error
            ? ValueTask.FromResult<ObjectPutOutcome>(error)
            : backend.PutStreamAsync(key, objectKey, content, effective, cancellationToken);
    }

    public ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string filePath,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        return PreparePut(key, options, out var backend, out var objectKey, out var effective) is { } error
            ? ValueTask.FromResult<ObjectPutOutcome>(error)
            : backend.PutFileAsync(key, objectKey, filePath, effective, cancellationToken);
    }

    public ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default) =>
        PreparePut(key, options, out var backend, out var objectKey, out var effective) is { } error
            ? ValueTask.FromResult<ObjectPutOutcome>(error)
            : backend.PutBytesAsync(key, objectKey, payload, effective, cancellationToken);

    public ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        ObjectGetOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effective = options ?? ObjectGetOptions.Default;
        if (Prepare(key, out var backend, out var objectKey) is { } error)
        {
            return ValueTask.FromResult<ObjectStreamOutcome>(error);
        }

        return effective.Range is { IsValid: false } range
            ? ValueTask.FromResult<ObjectStreamOutcome>(StorageError.InvalidRange(range))
            : backend.OpenReadAsync(key, objectKey, effective, cancellationToken);
    }

    public ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        long maxBytes,
        bool skipSidecar,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        return Prepare(key, out var backend, out var objectKey) is { } error
            ? ValueTask.FromResult<ObjectBytesOutcome>(error)
            : backend.GetBytesAsync(key, objectKey, maxBytes, skipSidecar, cancellationToken);
    }

    public ValueTask<ObjectHeadOutcome> HeadAsync(string key, CancellationToken cancellationToken = default) =>
        Prepare(key, out var backend, out var objectKey) is { } error
            ? ValueTask.FromResult<ObjectHeadOutcome>(error)
            : backend.HeadAsync(key, objectKey, cancellationToken);

    public ValueTask<ObjectDeleteOutcome> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        Prepare(key, out var backend, out var objectKey) is { } error
            ? ValueTask.FromResult<ObjectDeleteOutcome>(error)
            : backend.DeleteAsync(key, objectKey, cancellationToken);

    public ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (_backend is not { } backend)
        {
            return ValueTask.FromResult<BatchDeleteOutcome>(StorageError.Disabled());
        }

        if (keys.Count == 0)
        {
            return ValueTask.FromResult<BatchDeleteOutcome>(new BatchDeleteResult(0, []));
        }

        var items = new (string Key, string ObjectKey)[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            if (ValidateKey(keys[i], out var objectKey) is { } keyError)
            {
                return ValueTask.FromResult<BatchDeleteOutcome>(keyError);
            }

            items[i] = (keys[i], objectKey);
        }

        return backend.DeleteBatchAsync(items, cancellationToken);
    }

    public ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_backend is not { } backend)
        {
            return ValueTask.FromResult<ObjectListPageOutcome>(StorageError.Disabled());
        }

        var effective = options ?? ObjectListOptions.Default;
        return ValidatePrefix(effective.Prefix, out var objectPrefix) is { } prefixError
            ? ValueTask.FromResult<ObjectListPageOutcome>(prefixError)
            : backend.ListPageAsync(effective, objectPrefix, cancellationToken);
    }

    public ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        return Prepare(key, out var backend, out var objectKey) is { } error
            ? ValueTask.FromResult<ObjectDeleteOutcome>(error)
            : backend.AbortMultipartUploadAsync(key, objectKey, uploadId, cancellationToken);
    }

    public void Dispose()
    {
        if (_backend is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return StorageStreams.DefaultContentType;
        }

        if (IsSimpleMediaType(contentType))
        {
            return contentType;
        }

        return MediaTypeHeaderValue.TryParse(contentType, out var parsed)
            ? parsed.ToString()
            : StorageStreams.DefaultContentType;
    }

    private static bool IsSimpleMediaType(string value)
    {
        var slashIndex = -1;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '/')
            {
                if (slashIndex >= 0 || i == 0 || i == value.Length - 1)
                {
                    return false;
                }

                slashIndex = i;
                continue;
            }

            if (!IsHttpTokenChar(c))
            {
                return false;
            }
        }

        return slashIndex > 0;
    }

    private static bool IsHttpTokenChar(char c) =>
        c is (>= 'a' and <= 'z')
            or (>= 'A' and <= 'Z')
            or (>= '0' and <= '9')
            or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private StorageError? Prepare(string key, out ObjectBackend backend, out string objectKey)
    {
        objectKey = string.Empty;
        if (_backend is null)
        {
            backend = null!;
            return StorageError.Disabled();
        }

        backend = _backend;
        return ValidateKey(key, out objectKey);
    }

    private StorageError? PreparePut(
        string key,
        ObjectPutOptions? options,
        out ObjectBackend backend,
        out string objectKey,
        out ObjectPutOptions effective)
    {
        var supplied = options ?? ObjectPutOptions.Default;
        if (supplied.SkipSidecar && _config.Mode == StorageBackendMode.LocalDisk)
        {
            effective = supplied;
        }
        else
        {
            var normalized = NormalizeContentType(supplied.ContentType);
            effective = ReferenceEquals(normalized, supplied.ContentType)
                ? supplied
                : supplied with { ContentType = normalized };
        }

        if (Prepare(key, out backend, out objectKey) is { } error)
        {
            return error;
        }

        return StorageKeyRules.ValidateMetadata(effective.Metadata) is { } metaReason
            ? StorageError.InvalidMetadata(metaReason)
            : null;
    }

    private StorageError? ValidateKey(string key, out string objectKey)
    {
        objectKey = string.Empty;
        if (StorageKeyRules.ValidateKey(key) is { } reason)
        {
            return StorageError.InvalidKey(reason);
        }

        var combined = _config.ToObjectKey(key);
        if (StorageKeyRules.ValidateKey(combined) is { } combinedReason)
        {
            return StorageError.InvalidKey(combinedReason);
        }

        objectKey = combined;
        return null;
    }

    private StorageError? ValidatePrefix(string prefix, out string objectPrefix)
    {
        objectPrefix = string.Empty;
        if (StorageKeyRules.ValidatePrefix(prefix) is { } reason)
        {
            return StorageError.InvalidKey(reason);
        }

        var combined = _config.ToObjectKey(prefix);
        if (StorageKeyRules.ValidatePrefix(combined) is { } combinedReason)
        {
            return StorageError.InvalidKey(combinedReason);
        }

        objectPrefix = combined;
        return null;
    }
}
