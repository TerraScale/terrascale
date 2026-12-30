using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed partial class DatabaseClient
{
    internal DatabaseClient(SdkTransport transport, string? projectId, string name)
    {
        Transport = transport;
        ProjectId = projectId ?? string.Empty;
        Name = name;
        Path = projectId is { Length: > 0 } scoped
            ? $"{ProjectsClient.ProjectPath(scoped)}/databases/{SdkPath.Segment(name)}"
            : $"{DatabasesClient.RootPath}/{SdkPath.Segment(name)}";
    }

    public string ProjectId { get; }

    public string Name { get; }

    public bool IsProjectInferred => ProjectId.Length == 0;

    internal SdkTransport Transport { get; }

    internal string Path { get; }

    public CollectionClient Collection(string name) => new(this, name);

    public CollectionClient<T> Collection<T>()
    {
        var (typeInfo, codec) = TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions);
        return new(new CollectionClient(this, CollectionNameOf<T>()), typeInfo, codec);
    }

    public CollectionClient<T> Collection<T>(string name)
    {
        var (typeInfo, codec) = TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions);
        return new(new CollectionClient(this, name), typeInfo, codec);
    }

    public CollectionClient<T> Collection<T>(string name, JsonTypeInfo<T> jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var codec = TerraScaleCodecRegistry.TryGetCodec<T>(out var registered) && ReferenceEquals(registered.TypeInfo, jsonTypeInfo)
            ? registered
            : null;
        return new(new CollectionClient(this, name), jsonTypeInfo, codec);
    }

    public TransactionBuilder Transaction() => new(this);

    public Task<ListCollectionsOutcome> ListCollectionsAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<ItemsResponse<CollectionDefinition>, ListCollectionsOutcome>(
            $"{Path}/collections",
            SdkWireJsonContext.Default.ItemsResponseCollectionDefinition,
            static body => body.Items,
            cancellationToken);

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        CreateCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<CreateCollectionRequest, CollectionDefinition, CreateCollectionOutcome>(
            HttpMethod.Post,
            $"{Path}/collections",
            request,
            SdkWireJsonContext.Default.CreateCollectionRequest,
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        string name,
        CollectionSchemaBuilder schema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return CreateCollectionAsync(schema.Build(name), cancellationToken);
    }

    public Task<CreateCollectionOutcome> CreateCollectionAsync(
        string name,
        CollectionMode mode,
        CancellationToken cancellationToken = default) =>
        CreateCollectionAsync(new CreateCollectionRequest(name, mode), cancellationToken);

    public Task<CreateCollectionsOutcome> CreateCollectionsAsync(
        IReadOnlyList<CreateCollectionRequest> collections,
        bool skipExisting = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(collections);
        return Transport.SendBodyAsync<CreateCollectionsRequest, CreatedCollections, CreateCollectionsOutcome>(
            HttpMethod.Post,
            $"{Path}/collections/bulk/create",
            new CreateCollectionsRequest(collections, skipExisting),
            SdkWireJsonContext.Default.CreateCollectionsRequest,
            SdkWireJsonContext.Default.CreatedCollections,
            static body => body,
            cancellationToken);
    }

    public Task<GetCollectionOutcome> GetCollectionAsync(string name, CancellationToken cancellationToken = default) =>
        Transport.GetAsync<CollectionDefinition, GetCollectionOutcome>(
            CollectionPath(name),
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);

    public Task<DropCollectionOutcome> DropCollectionAsync(string name, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DropCollectionOutcome>(
            CollectionPath(name),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<AddFieldOutcome> AddFieldAsync(string collection, FieldDefinition field, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        return Transport.SendBodyAsync<AddFieldRequest, CollectionDefinition, AddFieldOutcome>(
            HttpMethod.Post,
            $"{CollectionPath(collection)}/fields",
            new AddFieldRequest(field),
            SdkWireJsonContext.Default.AddFieldRequest,
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<AddRelationOutcome> AddRelationAsync(
        string collection,
        RelationDefinition relation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relation);
        return Transport.SendBodyAsync<AddRelationRequest, CollectionDefinition, AddRelationOutcome>(
            HttpMethod.Post,
            $"{CollectionPath(collection)}/relations",
            new AddRelationRequest(relation),
            SdkWireJsonContext.Default.AddRelationRequest,
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<AddRelationOutcome> AddRelationAsync(
        string collection,
        string name,
        string targetCollection,
        string localField,
        string targetField = "id",
        bool many = false,
        CancellationToken cancellationToken = default) =>
        AddRelationAsync(
            collection,
            CollectionSchemaBuilder.DefineRelation(name, targetCollection, localField, targetField, many),
            cancellationToken);

    public Task<CreateIndexOutcome> CreateIndexAsync(
        string collection,
        CreateIndexRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Transport.SendBodyAsync<CreateIndexRequest, CollectionDefinition, CreateIndexOutcome>(
            HttpMethod.Post,
            $"{CollectionPath(collection)}/indexes",
            request,
            SdkWireJsonContext.Default.CreateIndexRequest,
            SdkWireJsonContext.Default.CollectionDefinition,
            static body => body,
            cancellationToken);
    }

    public Task<CreateIndexOutcome> CreateIndexAsync(
        string collection,
        string name,
        IReadOnlyList<string> fields,
        bool unique = false,
        CancellationToken cancellationToken = default) =>
        CreateIndexAsync(collection, new CreateIndexRequest(name, fields, unique), cancellationToken);

    public Task<DropIndexOutcome> DropIndexAsync(string collection, string index, CancellationToken cancellationToken = default) =>
        Transport.DeleteAsync<DeletedResponse, DropIndexOutcome>(
            $"{CollectionPath(collection)}/indexes/{SdkPath.Segment(index)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<CommitTransactionOutcome> CommitTransactionAsync(
        TransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendTransactionAsync(SdkTransport.Json(request, SdkWireJsonContext.Default.TransactionRequest), cancellationToken);
    }

    internal Task<CommitTransactionOutcome> SendTransactionAsync(HttpContent content, CancellationToken cancellationToken) =>
        Transport.SendReadAsync<TransactionResponse, CommitTransactionOutcome>(
            HttpMethod.Post,
            $"{Path}/transactions",
            content,
            StoredDocumentReader.ReadTransaction,
            static body => body,
            cancellationToken);

    internal string CollectionPath(string name) => $"{Path}/collections/{SdkPath.Segment(name)}";

    internal static string CollectionNameOf<T>() =>
        TerraScaleCodecRegistry.TryGetCollectionName<T>(out var name)
            ? name
            : throw new InvalidOperationException(
                $"Type '{typeof(T).FullName}' has no TerraScale collection name. "
                + "Add [TerraScaleCollection(\"name\")] to the type, call TerraScaleCodecRegistry.RegisterCollectionName<T>(name), "
                + "or pass the collection name explicitly.");
}
