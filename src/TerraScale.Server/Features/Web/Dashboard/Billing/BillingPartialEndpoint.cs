using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Billing;

public sealed class BillingPartialEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    DocumentEngine engine,
    ServerConfig config,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/billing");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await RenderAsync(user, cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> RenderAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => ShowUsage(await MeasureAsync(projects, cancellationToken)),
            SystemStorageError error => AppShellTemplate.ToastStream("error", $"Could not load usage: {error.Message}"),
        };
    }

    private IResult ShowUsage(BillingSnapshot snapshot)
    {
        var html = BillingTemplates.RenderWorkspace(snapshot, config);
        return DatastarSse.Stream(async (sse, cancellationToken) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, BillingTemplates.ViewSignals, cancellationToken: cancellationToken);
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: cancellationToken);
        });
    }

    private async ValueTask<BillingSnapshot> MeasureAsync(IReadOnlyList<ProjectInfo> projects, CancellationToken cancellationToken)
    {
        var total = UsageTally.Empty;
        for (var i = 0; i < projects.Count; i++)
        {
            total = total.Add(await MeasureProjectAsync(projects[i].Id, cancellationToken));
        }

        return new BillingSnapshot(projects.Count, total, timeProvider.GetUtcNow());
    }

    private async ValueTask<UsageTally> MeasureProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var databases = await systemStore.ListDatabasesAsync(projectId, cancellationToken);
        var databaseUsage = databases switch
        {
            IReadOnlyList<DatabaseInfo> items => await MeasureDatabasesAsync(projectId, items, cancellationToken),
            SystemStorageError => UsageTally.Failed,
        };
        var buckets = await systemStore.ListBucketsAsync(projectId, cancellationToken);
        var bucketUsage = buckets switch
        {
            IReadOnlyList<BucketInfo> items => await MeasureBucketsAsync(items, cancellationToken),
            SystemStorageError => UsageTally.Failed,
        };
        var keys = await systemStore.ListApiKeysAsync(projectId, cancellationToken);
        var keyUsage = keys switch
        {
            IReadOnlyList<ApiKeyInfo> items => UsageTally.Empty with { ApiKeys = items.Count },
            SystemStorageError => UsageTally.Failed,
        };
        return databaseUsage.Add(bucketUsage).Add(keyUsage);
    }

    private async ValueTask<UsageTally> MeasureDatabasesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken)
    {
        var total = UsageTally.Empty with { Databases = databases.Count };
        for (var i = 0; i < databases.Count; i++)
        {
            var databaseKey = SystemStore.ProjectDbKey(projectId, databases[i].Name);
            var collections = await engine.ListCollectionsAsync(databaseKey, cancellationToken);
            var collectionUsage = collections switch
            {
                IReadOnlyList<CollectionDefinition> items => await MeasureCollectionsAsync(databaseKey, items, cancellationToken),
                StorageFailure => UsageTally.Failed,
            };
            total = total.Add(collectionUsage);
        }

        return total;
    }

    private async ValueTask<UsageTally> MeasureCollectionsAsync(
        string databaseKey,
        IReadOnlyList<CollectionDefinition> collections,
        CancellationToken cancellationToken)
    {
        var total = UsageTally.Empty with { Collections = collections.Count };
        for (var i = 0; i < collections.Count; i++)
        {
            var counted = await engine.QueryAsync(databaseKey, collections[i].Name, new QueryRequest(Limit: 1), cancellationToken);
            var documentUsage = counted switch
            {
                QueryResponse response => UsageTally.Empty with { Documents = response.Total },
                CollectionNotFound => UsageTally.Failed,
                EngineValidationFailure => UsageTally.Failed,
                StorageFailure => UsageTally.Failed,
            };
            total = total.Add(documentUsage);
        }

        return total;
    }

    private async ValueTask<UsageTally> MeasureBucketsAsync(IReadOnlyList<BucketInfo> buckets, CancellationToken cancellationToken)
    {
        var total = UsageTally.Empty with { Buckets = buckets.Count };
        for (var i = 0; i < buckets.Count; i++)
        {
            var objects = await systemStore.ListObjectsAsync(buckets[i].Id, null, cancellationToken);
            var objectUsage = objects switch
            {
                IReadOnlyList<ObjectInfo> items => UsageTally.Empty with { Objects = items.Count, StorageBytes = items.Sum(item => item.SizeBytes) },
                SystemStorageError => UsageTally.Failed,
            };
            total = total.Add(objectUsage);
        }

        return total;
    }
}
