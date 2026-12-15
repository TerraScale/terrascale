using System.Collections.Frozen;

namespace TerraScale.Server.Infrastructure;

public readonly record struct PlatformLegacyLayout;

public readonly record struct PlatformSplitLayout(string Source);

public readonly record struct PlatformLayoutRefused(string Reason);

public readonly union PlatformLayoutOutcome(PlatformLegacyLayout, PlatformSplitLayout, PlatformLayoutRefused, SystemStorageError);

public readonly record struct PlatformLayoutRecorded(string Source);

public readonly union PlatformLayoutRecordOutcome(PlatformLayoutRecorded, PlatformLayoutRefused, SystemStorageError);

public static partial class PlatformStorage
{
    public const string SystemDb = PlatformMigrationLayout.SystemDb;
    public const string AuthDbKey = PlatformMigrationLayout.AuthDb;
    public const string DashboardDbKey = PlatformMigrationLayout.DashboardDb;
    public const string LayoutCollection = PlatformMigrationLayout.LayoutCollection;
    public const string LayoutDocumentId = PlatformMigrationLayout.LayoutDocumentId;
    public const string SplitLayoutName = PlatformMigrationLayout.SplitLayoutName;
    public const string FreshSource = PlatformMigrationLayout.FreshSource;
    public const string MigrationSource = PlatformMigrationLayout.MigrationSource;

    private const int Unresolved = 0;
    private const int Legacy = 1;
    private const int Split = 2;

    private static int _layout;

    public static FrozenSet<string> AuthCollections => PlatformMigrationLayout.AuthCollections;

    public static IReadOnlyList<string> UserScopedSystemCollections { get; } =
        ["project_members", "subscriptions", "request_budgets", "storage_budgets", "request_alerts"];

    public static bool IsResolved => Volatile.Read(ref _layout) != Unresolved;

    public static bool IsSplit => Volatile.Read(ref _layout) == Split;

    public static string AuthDb => IsSplit ? AuthDbKey : SystemDb;

    public static bool IsIdentityStore(string databaseKey) =>
        string.Equals(databaseKey, SystemDb, StringComparison.Ordinal)
        || (IsSplit && string.Equals(databaseKey, AuthDbKey, StringComparison.Ordinal));

    public static string DatabaseForCollection(string collection) =>
        IsSplit && AuthCollections.Contains(collection) ? AuthDbKey : SystemDb;

    public static bool IsPlatformEngineKey(string databaseKey) =>
        string.Equals(databaseKey, SystemDb, StringComparison.Ordinal)
        || string.Equals(databaseKey, AuthDbKey, StringComparison.Ordinal)
        || string.Equals(databaseKey, DashboardDbKey, StringComparison.Ordinal);

    public static string ResolveEngineKey(string projectId, string databaseName)
    {
        if (PlatformIdentity.IsSystemDatabase(projectId, databaseName))
        {
            return SystemDb;
        }

        if (IsSplit && PlatformIdentity.IsAuthDatabase(projectId, databaseName))
        {
            return AuthDbKey;
        }

        if (IsSplit && PlatformIdentity.IsDashboardDatabase(projectId, databaseName))
        {
            return DashboardDbKey;
        }

        return SystemStore.ProjectDbKey(projectId, databaseName);
    }

    private static PlatformLayoutOutcome Commit(PlatformLayoutOutcome outcome)
    {
        var wanted = outcome switch
        {
            PlatformLegacyLayout => Legacy,
            PlatformSplitLayout => Split,
            PlatformLayoutRefused => Unresolved,
            SystemStorageError => Unresolved,
        };
        if (wanted == Unresolved)
        {
            return outcome;
        }

        var previous = Interlocked.CompareExchange(ref _layout, wanted, Unresolved);
        return previous == Unresolved || previous == wanted
            ? outcome
            : new PlatformLayoutRefused("The platform storage layout cannot change while the server is running.");
    }
}
