using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public static class PlatformReplication
{
    public const string LayoutHeader = "X-TerraScale-Platform-Layout";
    public const string LegacyLayout = "legacy";
    public const string SplitLayout = "split";
    public const string UnresolvedLayout = "unresolved";
    public const string LayoutMismatchCode = "platform_layout_mismatch";

    private static readonly string[] LegacyStores = [PlatformStorage.SystemDb];
    private static readonly string[] SplitStores = [PlatformStorage.SystemDb, PlatformStorage.AuthDbKey, PlatformStorage.DashboardDbKey];

    public static string LocalLayout =>
        !PlatformStorage.IsResolved ? UnresolvedLayout : PlatformStorage.IsSplit ? SplitLayout : LegacyLayout;

    public static IReadOnlyList<string> Stores => PlatformStorage.IsSplit ? SplitStores : LegacyStores;

    public static bool IsStore(string? databaseKey) =>
        databaseKey is { Length: > 0 } key && PlatformStorage.IsPlatformEngineKey(key);

    public static bool IsSplitOnlyStore(string databaseKey) =>
        string.Equals(databaseKey, PlatformStorage.AuthDbKey, StringComparison.Ordinal)
        || string.Equals(databaseKey, PlatformStorage.DashboardDbKey, StringComparison.Ordinal);

    public static bool IsReplicatedStore(string databaseKey) =>
        string.Equals(databaseKey, PlatformStorage.SystemDb, StringComparison.Ordinal)
        || (PlatformStorage.IsSplit && IsSplitOnlyStore(databaseKey));

    public static string Normalize(string? layout) => layout is { Length: > 0 } known ? known : LegacyLayout;

    public static bool Matches(string? remoteLayout) =>
        PlatformStorage.IsResolved && string.Equals(Normalize(remoteLayout), LocalLayout, StringComparison.Ordinal);

    public static string? RequesterLayout(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Headers[LayoutHeader].ToString() is { Length: > 0 } layout ? layout : null;
    }

    public static bool AdmitsRequester(HttpContext context, string databaseKey) =>
        !IsStore(databaseKey) || Matches(RequesterLayout(context));

    public static bool AdmitsLayout(string? requesterLayout, string databaseKey) =>
        !IsStore(databaseKey) || Matches(requesterLayout);

    public static string MismatchMessage(string databaseKey, string? remoteLayout) =>
        $"Platform store '{databaseKey}' is not exchanged with a node whose platform layout is '{Normalize(remoteLayout)}'; this node uses '{LocalLayout}'.";

    public static IResult MismatchResult(string databaseKey, string? remoteLayout) =>
        PeerAuth.ErrorResult(StatusCodes.Status409Conflict, LayoutMismatchCode, MismatchMessage(databaseKey, remoteLayout));
}
