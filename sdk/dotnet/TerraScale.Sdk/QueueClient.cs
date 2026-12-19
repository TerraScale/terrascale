using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed class QueueClient
{
    internal QueueClient(DatabaseClient database, QueueOptions options)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Collection);
        if (!QueueRecordFormat.IsValidTenant(options.Tenant))
        {
            throw new ArgumentException(
                $"Tenant must be at most {QueueRecordFormat.MaxNameLength} characters of letters, digits, '_', '-', '.' or ':'.",
                nameof(options));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxAttempts, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ScanLimit, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ScanLimit, 100, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.VisibilityTimeout, TimeSpan.FromSeconds(1), nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryBaseDelay, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryMaxDelay, options.RetryBaseDelay, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.ConsumerId);
        Database = database;
        Options = options;
        Store = database.Collection(options.Collection);
    }

    public DatabaseClient Database { get; }

    public QueueOptions Options { get; }

    public string Tenant => Options.Tenant;

    public CollectionClient Store { get; }

    internal TimeProvider TimeProvider => Database.Transport.TimeProvider;

    public QueueClient ForTenant(string tenant) => new(Database, Options with { Tenant = tenant });

    public QueueHandle<T> Queue<T>(string name)
    {
        var (typeInfo, codec) = TerraScaleCodecRegistry.ResolveWithCodec<T>(Database.Transport.UserJsonOptions);
        return new(this, name, typeInfo, codec);
    }

    public QueueHandle<T> Queue<T>(string name, JsonTypeInfo<T> payloadTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(payloadTypeInfo);
        var codec = TerraScaleCodecRegistry.TryGetCodec<T>(out var registered) && ReferenceEquals(registered.TypeInfo, payloadTypeInfo)
            ? registered
            : null;
        return new(this, name, payloadTypeInfo, codec);
    }

    public async Task<EnsureQueueStoreOutcome> EnsureAsync(CancellationToken cancellationToken = default)
    {
        var created = await Store.CreateCollectionAsync(CollectionMode.Schemaless, cancellationToken).ConfigureAwait(false);
        if (created is ApiFailure failed && failed.Code != ApiErrorCodes.CollectionExists)
        {
            return failed;
        }
        var isNew = created is CollectionDefinition;
        var definition = created is CollectionDefinition fresh
            ? (GetCollectionOutcome)fresh
            : await Store.GetDefinitionAsync(cancellationToken).ConfigureAwait(false);
        if (definition is ApiFailure unreadable)
        {
            return unreadable;
        }
        if (definition is CollectionDefinition existing && HasScanIndex(existing))
        {
            return new QueueStoreReady(Store.Name, isNew);
        }
        var index = await Store.CreateIndexAsync(QueueRecordFormat.ScanIndex, QueueRecordFormat.ScanIndexFields, false, cancellationToken).ConfigureAwait(false);
        return index switch
        {
            CollectionDefinition => new QueueStoreReady(Store.Name, isNew),
            ApiFailure failure => failure,
        };
    }

    private static bool HasScanIndex(CollectionDefinition definition)
    {
        foreach (var index in definition.Indexes)
        {
            if (index.Name == QueueRecordFormat.ScanIndex)
            {
                return true;
            }
        }
        return false;
    }
}

public sealed partial class DatabaseClient
{
    public QueueClient Queues() => new(this, new QueueOptions());

    public QueueClient Queues(QueueOptions options) => new(this, options);

    public QueueClient Queues(string tenant) => new(this, new QueueOptions { Tenant = tenant });
}
