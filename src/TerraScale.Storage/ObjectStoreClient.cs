namespace TerraScale.Storage;

public sealed class ObjectStoreClient : IDisposable
{
    private readonly StorageConfig _config;
    private readonly RemoteS3Backend? _remote;
    private readonly LocalCasBackend? _local;

    public ObjectStoreClient(StorageConfig config, TimeProvider timeProvider, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _config = config;
        switch (config.Mode)
        {
            case StorageBackendMode.RemoteS3:
                _remote = new RemoteS3Backend(config, timeProvider, httpClient);
                break;
            case StorageBackendMode.LocalDisk:
                _local = new LocalCasBackend(config.LocalDirectory, config.Bucket, timeProvider);
                break;
            case StorageBackendMode.Disabled:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(config), config.Mode, "Unsupported storage backend mode.");
        }
    }

    public StorageBackendMode Mode => _config.Mode;

    public bool IsEnabled => _config.IsEnabled;

    public StorageConfig Config => _config;

    public Uri BuildObjectUri(string? key = null, string query = "")
    {
        if (_remote is null)
        {
            throw new InvalidOperationException("BuildObjectUri requires RemoteS3 mode.");
        }

        string? objectKey = null;
        if (!string.IsNullOrEmpty(key))
        {
            if (StorageKeyRules.ValidateKey(key) is { } keyError)
            {
                throw new ArgumentException(keyError, nameof(key));
            }

            objectKey = _config.ToObjectKey(key);
            if (StorageKeyRules.ValidateKey(objectKey) is { } fullKeyError)
            {
                throw new ArgumentException(fullKeyError, nameof(key));
            }
        }

        return _remote.BuildObjectUri(objectKey, query);
    }

    public Uri PresignGet(string key, TimeSpan expiresIn) => Presign(HttpMethod.Get, key, expiresIn);

    public Uri PresignPut(string key, TimeSpan expiresIn) => Presign(HttpMethod.Put, key, expiresIn);

    public ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        Stream content,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(StorageError.Disabled());
        }

        var effectiveOptions = options ?? ObjectPutOptions.Default;
        if (ValidateKeyAndMetadata(key, effectiveOptions.Metadata, out var objectKey) is { } validationError)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(validationError);
        }

        return _remote is not null
            ? _remote.PutStreamAsync(key, objectKey, content, effectiveOptions, cancellationToken)
            : _local!.PutStreamAsync(key, objectKey, content, effectiveOptions, cancellationToken);
    }

    public ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string filePath,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(StorageError.Disabled());
        }

        var effectiveOptions = options ?? ObjectPutOptions.Default;
        if (ValidateKeyAndMetadata(key, effectiveOptions.Metadata, out var objectKey) is { } validationError)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(validationError);
        }

        return _remote is not null
            ? _remote.PutFileAsync(key, objectKey, filePath, effectiveOptions, cancellationToken)
            : _local!.PutFileAsync(key, objectKey, filePath, effectiveOptions, cancellationToken);
    }

    public ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(StorageError.Disabled());
        }

        var effectiveOptions = options ?? ObjectPutOptions.Default;
        if (ValidateKeyAndMetadata(key, effectiveOptions.Metadata, out var objectKey) is { } validationError)
        {
            return ValueTask.FromResult<ObjectPutOutcome>(validationError);
        }

        return _remote is not null
            ? _remote.PutBytesAsync(key, objectKey, payload, effectiveOptions, cancellationToken)
            : _local!.PutBytesAsync(key, objectKey, payload, effectiveOptions, cancellationToken);
    }

    public ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        ObjectGetOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectStreamOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectStreamOutcome>(keyError);
        }

        var effectiveOptions = options ?? ObjectGetOptions.Default;
        return _remote is not null
            ? _remote.OpenReadAsync(key, objectKey, effectiveOptions, cancellationToken)
            : _local!.OpenReadAsync(key, objectKey, effectiveOptions, cancellationToken);
    }

    public ValueTask<ObjectFileOutcome> GetToFileAsync(
        string key,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectFileOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectFileOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.GetToFileAsync(key, objectKey, destinationPath, maxBytes, cancellationToken)
            : _local!.GetToFileAsync(key, objectKey, destinationPath, maxBytes, cancellationToken);
    }

    public ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectBytesOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectBytesOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.GetBytesAsync(key, objectKey, maxBytes, cancellationToken)
            : _local!.GetBytesAsync(key, objectKey, maxBytes, cancellationToken);
    }

    public ValueTask<ObjectHeadOutcome> HeadAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectHeadOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectHeadOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.HeadAsync(key, objectKey, cancellationToken)
            : _local!.HeadAsync(key, objectKey, cancellationToken);
    }

    public ValueTask<ObjectDeleteOutcome> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectDeleteOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectDeleteOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.DeleteAsync(key, objectKey, cancellationToken)
            : ValueTask.FromResult(_local!.Delete(key, objectKey));
    }

    public ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<BatchDeleteOutcome>(StorageError.Disabled());
        }

        if (keys.Count == 0)
        {
            return ValueTask.FromResult<BatchDeleteOutcome>(new BatchDeleteResult(0, []));
        }

        var objectKeys = new string[keys.Count];
        var pairs = new (string Key, string ObjectKey)[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            if (ValidateKey(keys[i], out var objectKey) is { } keyError)
            {
                return ValueTask.FromResult<BatchDeleteOutcome>(keyError);
            }

            objectKeys[i] = objectKey;
            pairs[i] = (keys[i], objectKey);
        }

        return _remote is not null
            ? _remote.DeleteBatchAsync(objectKeys, cancellationToken)
            : ValueTask.FromResult(_local!.DeleteBatch(pairs));
    }

    public ValueTask<ObjectCopyOutcome> CopyAsync(
        string sourceKey,
        string destinationKey,
        IReadOnlyDictionary<string, string>? metadata = null,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectCopyOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(sourceKey, out var sourceObjectKey) is { } srcError)
        {
            return ValueTask.FromResult<ObjectCopyOutcome>(srcError);
        }

        if (ValidateKeyAndMetadata(destinationKey, metadata, out var destinationObjectKey) is { } dstError)
        {
            return ValueTask.FromResult<ObjectCopyOutcome>(dstError);
        }

        return _remote is not null
            ? _remote.CopyAsync(sourceKey, sourceObjectKey, destinationKey, destinationObjectKey, metadata, contentType, cancellationToken)
            : _local!.CopyAsync(sourceKey, sourceObjectKey, destinationKey, destinationObjectKey, metadata, contentType, cancellationToken);
    }

    public ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectListPageOutcome>(StorageError.Disabled());
        }

        var effectiveOptions = options ?? ObjectListOptions.Default;
        if (ValidatePrefix(effectiveOptions.Prefix, out var objectPrefix) is { } prefixError)
        {
            return ValueTask.FromResult<ObjectListPageOutcome>(prefixError);
        }

        return _remote is not null
            ? _remote.ListPageAsync(effectiveOptions, objectPrefix, cancellationToken)
            : ValueTask.FromResult(_local!.ListPage(effectiveOptions, objectPrefix, _config.FromObjectKey));
    }

    public ValueTask<ObjectListOutcome> ListObjectsAsync(
        string prefix = "",
        int maxKeys = 1000,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectListOutcome>(StorageError.Disabled());
        }

        if (ValidatePrefix(prefix, out var objectPrefix) is { } prefixError)
        {
            return ValueTask.FromResult<ObjectListOutcome>(prefixError);
        }

        return _remote is not null
            ? _remote.ListAllAsync(objectPrefix, maxKeys, cancellationToken)
            : ValueTask.FromResult(_local!.ListAll(objectPrefix, maxKeys, _config.FromObjectKey));
    }

    public ValueTask<MultipartStartOutcome> CreateMultipartUploadAsync(
        string key,
        string contentType = StorageStreams.DefaultContentType,
        IReadOnlyDictionary<string, string>? metadata = null,
        bool useCrc32C = true,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ValueTask.FromResult<MultipartStartOutcome>(StorageError.Disabled());
        }

        if (ValidateKeyAndMetadata(key, metadata, out var objectKey) is { } validationError)
        {
            return ValueTask.FromResult<MultipartStartOutcome>(validationError);
        }

        return _remote is not null
            ? _remote.CreateMultipartUploadAsync(key, objectKey, contentType, metadata, useCrc32C, cancellationToken)
            : ValueTask.FromResult(_local!.CreateMultipartUpload(key, objectKey, contentType, metadata));
    }

    public ValueTask<MultipartPartOutcome> UploadPartAsync(
        string key,
        string uploadId,
        int partNumber,
        ReadOnlyMemory<byte> payload,
        bool computeCrc32C = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<MultipartPartOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<MultipartPartOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.UploadPartAsync(objectKey, uploadId, partNumber, payload, computeCrc32C, cancellationToken)
            : _local!.UploadPartAsync(uploadId, partNumber, payload, computeCrc32C, cancellationToken);
    }

    public ValueTask<MultipartCompleteOutcome> CompleteMultipartUploadAsync(
        string key,
        string uploadId,
        IReadOnlyList<MultipartPartUploaded> parts,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        ArgumentNullException.ThrowIfNull(parts);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<MultipartCompleteOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<MultipartCompleteOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.CompleteMultipartUploadAsync(key, objectKey, uploadId, parts, cancellationToken)
            : _local!.CompleteMultipartUploadAsync(key, objectKey, uploadId, parts, cancellationToken);
    }

    public ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        if (!IsEnabled)
        {
            return ValueTask.FromResult<ObjectDeleteOutcome>(StorageError.Disabled());
        }

        if (ValidateKey(key, out var objectKey) is { } keyError)
        {
            return ValueTask.FromResult<ObjectDeleteOutcome>(keyError);
        }

        return _remote is not null
            ? _remote.AbortMultipartUploadAsync(key, objectKey, uploadId, cancellationToken)
            : ValueTask.FromResult(_local!.AbortMultipartUpload(key, uploadId));
    }

    public void Dispose() => _remote?.Dispose();

    private Uri Presign(HttpMethod method, string key, TimeSpan expiresIn)
    {
        if (_remote is null)
        {
            throw new InvalidOperationException("Presigned URLs require RemoteS3 mode.");
        }

        if (StorageKeyRules.ValidateKey(key) is { } keyError)
        {
            throw new ArgumentException(keyError, nameof(key));
        }

        var objectKey = _config.ToObjectKey(key);
        if (StorageKeyRules.ValidateKey(objectKey) is { } fullKeyError)
        {
            throw new ArgumentException(fullKeyError, nameof(key));
        }

        return _remote.PresignUrl(method, objectKey, expiresIn);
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

    private StorageError? ValidateKeyAndMetadata(string key, IReadOnlyDictionary<string, string>? metadata, out string objectKey)
    {
        if (ValidateKey(key, out objectKey) is { } keyError)
        {
            return keyError;
        }

        if (StorageKeyRules.ValidateMetadata(metadata) is { } metaReason)
        {
            return StorageError.InvalidMetadata(metaReason);
        }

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
