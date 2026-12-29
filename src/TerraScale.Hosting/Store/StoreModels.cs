namespace TerraScale.Hosting;

public sealed record HostingDatabase(string DatabaseKey, bool LinkProjects);
public sealed record AppRecord(AppKey Key, IReadOnlyList<AppRelease> Releases, DateTimeOffset UpdatedAt)
{
    public string Version => Releases[0].Version;
}
public sealed record AppRecords(IReadOnlyList<AppRecord> Items);
public sealed record AppRecordPage(IReadOnlyList<AppRecord> Items, string? NextCursor);
public sealed record AppSnapshot(IReadOnlyDictionary<string, string> State, DateTimeOffset? UpdatedAt);
public readonly union AppRecordResult(AppRecord, HostingError);
public readonly union AppRecordsResult(AppRecords, HostingError);
public readonly union AppPageResult(AppRecordPage, HostingError);
public readonly union SnapshotResult(AppSnapshot, HostingError);
public readonly union AppBytesResult(byte[], HostingError);
