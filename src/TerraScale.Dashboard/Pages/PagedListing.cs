namespace TerraScale.Dashboard.Pages;

public readonly union PagedListingOutcome<T>(IReadOnlyList<T>, ApiFailure);

public static class PagedListing
{
    public const int PageSize = 1000;

    public static Task<PagedListingOutcome<ProjectInfo>> ProjectsAsync(TerraScaleClient sdk, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return AllAsync(async page => Step(await sdk.Projects.ListAsync(page, cancellationToken)));
    }

    public static Task<PagedListingOutcome<DatabaseInfo>> DatabasesAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return AllAsync(async page => Step(await sdk.Projects.ListDatabasesAsync(projectId, page, cancellationToken)));
    }

    public static Task<PagedListingOutcome<BucketInfo>> BucketsAsync(FilesClient files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        return AllAsync(async page => Step(await files.ListBucketsAsync(page, cancellationToken)));
    }

    public static Task<PagedListingOutcome<ApiKeyInfo>> ApiKeysAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return AllAsync(async page => Step(await sdk.Projects.ListApiKeysAsync(projectId, page, cancellationToken)));
    }

    public static Task<PagedListingOutcome<OAuthClientInfo>> OAuthClientsAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return AllAsync(async page => Step(await sdk.OAuthClients.ListOAuthClientsAsync(projectId, page, cancellationToken)));
    }

    private static PageStep<T> Step<T>(ListPageOutcome<T> outcome) => outcome switch
    {
        ItemPage<T> listed => new(listed.Items, listed.NextCursor, null),
        ApiFailure failure => new([], null, failure),
    };

    private static async Task<PagedListingOutcome<T>> AllAsync<T>(Func<PageOptions, Task<PageStep<T>>> fetch)
    {
        var items = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            var step = await fetch(new PageOptions(PageSize, cursor));
            if (step.Failure is { } failure)
            {
                return failure;
            }

            items.AddRange(step.Items);
            if (step.NextCursor is not { Length: > 0 } next || !seen.Add(next))
            {
                return (IReadOnlyList<T>)items;
            }

            cursor = next;
        }
    }

    private readonly record struct PageStep<T>(IReadOnlyList<T> Items, string? NextCursor, ApiFailure? Failure);
}
