namespace TerraScale;

public sealed record DatabaseFork(string Source, string? Label, string State, long DocumentsCopied, DateTimeOffset StartedAt, string? Error = null, long DocumentsTotal = 0);

public sealed record ForkDatabaseRequest(string Data, string? Label = null);

public sealed class DatabasesClient
{
    internal const string RootPath = "databases";

    private readonly SdkTransport _transport;

    internal DatabasesClient(SdkTransport transport) => _transport = transport;

    public Task<ListDatabasesOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListDatabasesOutcome>(RootPath, SdkWireJsonContext.Default.ItemsResponseDatabaseInfo, static body => body.Items, cancellationToken);

    public Task<ListPageOutcome<DatabaseInfo>> ListAsync(PageOptions page, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<DatabaseInfo>, ListPageOutcome<DatabaseInfo>>(
            ProjectsClient.WithPage(RootPath, page),
            SdkWireJsonContext.Default.ItemsResponseDatabaseInfo,
            static body => body.ToPage(),
            cancellationToken);

    public Task<CreateDatabaseOutcome> CreateAsync(string name, CancellationToken cancellationToken = default) =>
        CreateAsync(name, regions: null, cancellationToken);

    public Task<CreateDatabaseOutcome> CreateAsync(string name, IReadOnlyList<string>? regions, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return CreateAsync(new CreateDatabaseRequest(name) { Regions = regions }, cancellationToken);
    }

    public Task<CreateDatabaseOutcome> CreateAsync(CreateDatabaseRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Name);
        return _transport.SendBodyAsync<CreateDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post,
            RootPath,
            request,
            SdkWireJsonContext.Default.CreateDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);
    }

    public Task<CreateDatabaseOutcome> ForkAsync(string source, ForkDatabaseRequest request, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ForkDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post, $"{DatabasePath(source)}/fork", request, SdkWireJsonContext.Default.ForkDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo, static body => body, cancellationToken);

    public Task<GetDatabaseOutcome> GetAsync(string database, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseDetails, GetDatabaseOutcome>(DatabasePath(database), SdkWireJsonContext.Default.DatabaseDetails, static body => body, cancellationToken);

    public Task<UpdateDatabaseOutcome> SetConsistencyAsync(string database, string consistency, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateDatabaseRequest, DatabaseInfo, UpdateDatabaseOutcome>(
            HttpMethod.Patch,
            DatabasePath(database),
            new UpdateDatabaseRequest(consistency),
            SdkWireJsonContext.Default.UpdateDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteDatabaseOutcome> DeleteAsync(string database, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteDatabaseOutcome>(DatabasePath(database), SdkWireJsonContext.Default.DeletedResponse, static body => body, cancellationToken);

    private static string DatabasePath(string database) => $"{RootPath}/{SdkPath.Segment(database)}";
}
