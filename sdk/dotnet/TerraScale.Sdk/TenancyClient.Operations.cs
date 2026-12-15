using System.Text;

namespace TerraScale.Sdk;

public static class SchemaRolloutJobActions
{
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Retry = "retry";
}

public sealed partial class TenancyClient
{
    public const int MaxResolvedDatabases = 32;

    public Task<GetPersonalDatabaseOutcome> GetPersonalDatabaseAsync(
        string app,
        string userId,
        string name = "main",
        string environment = "production",
        string service = "app",
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DatabaseInfo, GetPersonalDatabaseOutcome>(
            SdkPath.WithQuery(
                $"{_path}/apps/{SdkPath.Segment(app)}/users/{SdkPath.Segment(userId)}/database",
                ("name", name),
                ("environment", environment),
                ("service", service)),
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);

    public Task<ListProvisioningIssuesOutcome> ListProvisioningIssuesAsync(PageOptions page = default, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProvisioningIssuePage, ListProvisioningIssuesOutcome>(
            ProjectsClient.WithPage($"{_path}/tenancy/issues", page),
            SdkWireJsonContext.Default.ProvisioningIssuePage,
            static body => body,
            cancellationToken);

    public Task<RetryProvisioningOutcome> RetryProvisioningAsync(string id, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<ProvisioningIssue, RetryProvisioningOutcome>(
            HttpMethod.Post,
            $"{_path}/tenancy/issues/{SdkPath.Segment(id)}/retry",
            EmptyObject(),
            SdkWireJsonContext.Default.ProvisioningIssue,
            static body => body,
            cancellationToken);

    public Task<CreateSchemaRolloutJobOutcome> CreateSchemaRolloutJobAsync(SchemaRolloutJobRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SchemaRolloutJobRequest, SchemaRolloutJob, CreateSchemaRolloutJobOutcome>(
            HttpMethod.Post,
            $"{_path}/schema-rollout-jobs",
            request,
            SdkWireJsonContext.Default.SchemaRolloutJobRequest,
            SdkWireJsonContext.Default.SchemaRolloutJob,
            static body => body,
            cancellationToken);
    }

    public Task<ListSchemaRolloutJobsOutcome> ListSchemaRolloutJobsAsync(PageOptions page = default, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SchemaRolloutJobPage, ListSchemaRolloutJobsOutcome>(
            ProjectsClient.WithPage($"{_path}/schema-rollout-jobs", page),
            SdkWireJsonContext.Default.SchemaRolloutJobPage,
            static body => body,
            cancellationToken);

    public Task<ControlSchemaRolloutJobOutcome> ControlSchemaRolloutJobAsync(string id, string action, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        if (action is not (SchemaRolloutJobActions.Pause or SchemaRolloutJobActions.Resume or SchemaRolloutJobActions.Retry))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Use pause, resume or retry.");
        }
        return _transport.SendJsonAsync<SchemaRolloutJob, ControlSchemaRolloutJobOutcome>(
            HttpMethod.Post,
            $"{_path}/schema-rollout-jobs/{SdkPath.Segment(id)}/{action}",
            EmptyObject(),
            SdkWireJsonContext.Default.SchemaRolloutJob,
            static body => body,
            cancellationToken);
    }

    public Task<ControlSchemaRolloutJobOutcome> PauseSchemaRolloutJobAsync(string id, CancellationToken cancellationToken = default) =>
        ControlSchemaRolloutJobAsync(id, SchemaRolloutJobActions.Pause, cancellationToken);

    public Task<ControlSchemaRolloutJobOutcome> ResumeSchemaRolloutJobAsync(string id, CancellationToken cancellationToken = default) =>
        ControlSchemaRolloutJobAsync(id, SchemaRolloutJobActions.Resume, cancellationToken);

    public Task<ControlSchemaRolloutJobOutcome> RetrySchemaRolloutJobAsync(string id, CancellationToken cancellationToken = default) =>
        ControlSchemaRolloutJobAsync(id, SchemaRolloutJobActions.Retry, cancellationToken);

    public Task<ResolveDatabasesOutcome> ResolveDatabasesAsync(IReadOnlyList<string> names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(names.Count, MaxResolvedDatabases, nameof(names));
        return _transport.SendBodyAsync<DatabaseHandlesRequest, DatabaseDirectoryPage, ResolveDatabasesOutcome>(
            HttpMethod.Post,
            $"{_path}/database-directory/resolve",
            new DatabaseHandlesRequest([.. names]),
            SdkWireJsonContext.Default.DatabaseHandlesRequest,
            SdkWireJsonContext.Default.DatabaseDirectoryPage,
            static body => body,
            cancellationToken);
    }

    private static StringContent EmptyObject() => new("{}", Encoding.UTF8, "application/json");
}
