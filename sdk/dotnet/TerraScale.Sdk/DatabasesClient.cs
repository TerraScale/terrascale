namespace TerraScale.Sdk;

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

    public Task<CreateDatabaseOutcome> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _transport.SendBodyAsync<CreateDatabaseRequest, DatabaseInfo, CreateDatabaseOutcome>(
            HttpMethod.Post,
            RootPath,
            new CreateDatabaseRequest(name),
            SdkWireJsonContext.Default.CreateDatabaseRequest,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);
    }

    public Task<GetDatabaseOutcome> GetAsync(string database, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseDetails, GetDatabaseOutcome>(DatabasePath(database), SdkWireJsonContext.Default.DatabaseDetails, static body => body, cancellationToken);

    public Task<DeleteDatabaseOutcome> DeleteAsync(string database, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, DeleteDatabaseOutcome>(DatabasePath(database), SdkWireJsonContext.Default.DeletedResponse, static body => body, cancellationToken);

    private static string DatabasePath(string database) => $"{RootPath}/{SdkPath.Segment(database)}";
}
