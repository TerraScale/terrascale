using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell.ViewModels;

public static class PaletteViewModel
{
    private const int DatabaseLimit = 200;
    private const int CollectionDatabaseLimit = 25;
    private const int Concurrency = 5;

    public static async ValueTask<IReadOnlyList<PaletteResource>> LoadAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var listed = await sdk.Projects.ListDatabasesAsync(projectId, new PageOptions(DatabaseLimit), cancellationToken);
        IReadOnlyList<DatabaseInfo> databases = listed switch
        {
            ItemPage<DatabaseInfo> page => page.Items,
            ApiFailure => [],
        };
        var collections = new IReadOnlyList<PaletteResource>[Math.Min(databases.Count, CollectionDatabaseLimit)];
        await Parallel.ForAsync(
            0,
            collections.Length,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            async (index, token) => collections[index] = await CollectionsAsync(sdk, projectId, databases[index].Name, token));
        return
        [
            .. databases.Select(database => new PaletteResource(
                PaletteResource.Database, database.Name, "Database", DatabasesRoutes.SelectUrl(projectId, database.Name))),
            .. collections.SelectMany(static items => items),
        ];
    }

    private static async ValueTask<IReadOnlyList<PaletteResource>> CollectionsAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        CancellationToken cancellationToken)
    {
        var client = sdk.Database(projectId, database);
        return await DatabaseTiers.ProbeAsync(client, cancellationToken) switch
        {
            DatabaseBrowsable => await client.ListCollectionsAsync(cancellationToken) switch
            {
                IReadOnlyList<CollectionDefinition> items =>
                [
                    .. items.Select(item => new PaletteResource(
                        PaletteResource.Collection, item.Name, $"Collection in {database}", DatabasesRoutes.DocumentsUrl(projectId, database, item.Name))),
                ],
                ApiFailure => [],
            },
            DatabaseCold => [],
            DatabaseTierUnknown => [],
        };
    }
}
