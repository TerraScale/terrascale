namespace TerraScale.Server.Infrastructure;

public readonly union ObjectLookupOutcome(ObjectInfo, SystemNotFound, SystemStorageError);

public sealed record BucketPage(IReadOnlyList<BucketInfo> Items, string? NextCursor);

public sealed record ObjectPage(IReadOnlyList<ObjectInfo> Items, string? NextCursor);

public readonly union BucketPageOutcome(BucketPage, SystemStorageError);

public readonly union ObjectPageOutcome(ObjectPage, SystemStorageError);
