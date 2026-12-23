using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public static class PlatformMigrationLayout
{
    public const string LastMigrationRevision = "the migration tool of TerraScale revision 01437e0245 (2026-12-22)";
    public const string SystemDb = "_system";
    public const string AuthDb = "_auth";
    public const string DashboardDb = "_dashboard";
    public const string LayoutCollection = "platform_layout";
    public const string LayoutDocumentId = "layout";
    internal const string FreshLayoutDocumentId = "fresh_layout";
    public const string LayoutField = "layout";
    public const string SourceField = "source";
    public const string RecordedAtField = "recorded_at";
    public const string SplitLayoutName = "split";
    public const string FreshSource = "fresh";
    public const string MigrationSource = "migration";
    public const string ReservedProjectId = "00000000000000000000000001";
    public const string ReservedAuthDatabaseId = "00000000000000000000000003";
    public const string ReservedAuthDatabaseName = "auth";
    public const string ReservedDashboardDatabaseId = "00000000000000000000000004";
    public const string ReservedDashboardDatabaseName = "dashboard";

    public static FrozenSet<string> AuthCollections { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        "users",
        "sessions",
        "auth_ledger",
        "auth_failures",
        "signing_keys",
        "oauth_clients",
        "oauth_authorizations",
        "oauth_tokens",
        "oauth_codes",
        "oauth_refresh_tokens",
        "social_accounts",
        "social_states",
        "oauth_consumed_consents",
        "email_verification_tokens",
        "password_reset_tokens",
        "login_codes",
        "magic_link_tokens",
        "email_change_tokens",
        "passkeys",
        "passkey_challenges",
        "user_mfa",
        "mfa_challenges");

    internal static async ValueTask<GetDocumentOutcome> ReadLayoutAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var recorded = await engine.GetDocumentAsync(databaseKey, LayoutCollection, LayoutDocumentId, cancellationToken: cancellationToken);
        return recorded switch
        {
            DocumentNotFound => await engine.GetDocumentAsync(databaseKey, LayoutCollection, FreshLayoutDocumentId, cancellationToken: cancellationToken),
            StoredDocument or CollectionNotFound or EngineValidationFailure or StorageFailure => recorded,
        };
    }
}
