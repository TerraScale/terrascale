namespace TerraScale.Engine.Query;

public static class VectorSearchLimits
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 1000;
    public const int MaxDimensions = 4096;
    public const int MaxCandidates = 20_000;
    public const long MaxScannedBytes = 64L * 1024 * 1024;
}

public sealed record VectorSearchRequest(
    string Field,
    IReadOnlyList<double> Vector,
    FilterNode? Where = null,
    int Limit = VectorSearchLimits.DefaultLimit);

public sealed record VectorSearchHit(string Id, double Score);

public sealed record VectorSearchResponse(IReadOnlyList<VectorSearchHit> Items);

public sealed record VectorSearchResult(VectorSearchResponse Response, long RowsRead);

public sealed record VectorSearchBudgetExceeded(string Message);

public readonly union VectorSearchOutcome(
    VectorSearchResult,
    CollectionNotFound,
    EngineValidationFailure,
    VectorSearchBudgetExceeded,
    StorageFailure);
