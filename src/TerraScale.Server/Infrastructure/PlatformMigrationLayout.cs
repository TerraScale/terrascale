using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed record CrossStoreReference(
    string Collection,
    string Field,
    string SourceDb,
    string TargetCollection,
    string TargetDb,
    OnDeleteAction OnDelete);

public static class PlatformMigrationLayout
{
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
    public const string UsersCollection = "users";
    public const string ProjectsCollection = "projects";
    public const string DatabasesCollection = "databases";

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

    public static IReadOnlyList<(string Collection, string Field, string Target)> OwnershipFields { get; } =
    [
        ("projects", "owner_id", UsersCollection),
        ("project_members", "user_id", UsersCollection),
        ("subscriptions", "user_id", UsersCollection),
        ("request_budgets", "user_id", UsersCollection),
        ("storage_budgets", "user_id", UsersCollection),
        ("request_alerts", "user_id", UsersCollection),
        ("oauth_clients", "project_id", ProjectsCollection),
    ];

    public static string SplitStoreFor(string collection) =>
        AuthCollections.Contains(collection) ? AuthDb : SystemDb;

    internal static async ValueTask<GetDocumentOutcome> ReadLayoutAsync(DocumentEngine engine, string databaseKey, CancellationToken cancellationToken)
    {
        var recorded = await engine.GetDocumentAsync(databaseKey, LayoutCollection, LayoutDocumentId, cancellationToken: cancellationToken);
        return recorded switch
        {
            DocumentNotFound => await engine.GetDocumentAsync(databaseKey, LayoutCollection, FreshLayoutDocumentId, cancellationToken: cancellationToken),
            StoredDocument or CollectionNotFound or EngineValidationFailure or StorageFailure => recorded,
        };
    }

    public static CreateCollectionRequest LayoutDefinition() =>
        new(
            LayoutCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(LayoutField, FieldType.Text, Required: true),
                new FieldDefinition(SourceField, FieldType.Text, Required: true),
                new FieldDefinition(RecordedAtField, FieldType.DateTime, Required: true),
            ]);

    public static JsonElement MarkerPayload(string source, DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(source);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(LayoutField, SplitLayoutName);
            writer.WriteString(SourceField, source);
            writer.WriteString(RecordedAtField, recordedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    public static bool IsRecognizedSource(string? source) =>
        string.Equals(source, FreshSource, StringComparison.Ordinal)
        || string.Equals(source, MigrationSource, StringComparison.Ordinal);

    public static IReadOnlyList<string> CrossStoreRefFields(IReadOnlyList<CollectionDefinition> systemCollections)
    {
        ArgumentNullException.ThrowIfNull(systemCollections);
        return systemCollections
            .Where(static collection => !AuthCollections.Contains(collection.Name)
                && !string.Equals(collection.Name, LayoutCollection, StringComparison.Ordinal))
            .SelectMany(static collection => collection.Fields
                .Where(static field => field is { Type: FieldType.Ref, RefCollection: { } target } && AuthCollections.Contains(target))
                .Select(field => $"{collection.Name}.{field.Name}"))
            .ToArray();
    }

    public static IReadOnlyList<CrossStoreReference> SplitCrossStoreReferences(IReadOnlyList<CollectionDefinition> legacyCollections)
    {
        ArgumentNullException.ThrowIfNull(legacyCollections);
        return legacyCollections
            .SelectMany(static collection => collection.Fields
                .Where(field => field is { Type: FieldType.Ref, RefCollection: { } target }
                    && !string.Equals(SplitStoreFor(target), SplitStoreFor(collection.Name), StringComparison.Ordinal))
                .Select(field => new CrossStoreReference(
                    collection.Name,
                    field.Name,
                    SplitStoreFor(collection.Name),
                    field.RefCollection!,
                    SplitStoreFor(field.RefCollection!),
                    field.OnDelete)))
            .ToArray();
    }

    public static CreateCollectionRequest ToSplitDefinition(CollectionDefinition legacy)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        var store = SplitStoreFor(legacy.Name);
        var fields = legacy.Fields
            .Select(field => field is { Type: FieldType.Ref, RefCollection: { } target }
                && !string.Equals(SplitStoreFor(target), store, StringComparison.Ordinal)
                    ? PlainIdField(field)
                    : field)
            .ToArray();
        var relations = legacy.Relations
            .Where(relation => string.Equals(SplitStoreFor(relation.TargetCollection), store, StringComparison.Ordinal))
            .ToArray();
        return new CreateCollectionRequest(legacy.Name, legacy.Mode, fields, legacy.Indexes, relations);
    }

    public static IReadOnlyList<string> DroppedRelations(CollectionDefinition legacy)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        var store = SplitStoreFor(legacy.Name);
        return legacy.Relations
            .Where(relation => !string.Equals(SplitStoreFor(relation.TargetCollection), store, StringComparison.Ordinal))
            .Select(relation => $"{legacy.Name}.{relation.Name}")
            .ToArray();
    }

    private static FieldDefinition PlainIdField(FieldDefinition field) =>
        new(
            field.Name,
            FieldType.Text,
            Required: field.Required,
            Unique: field.Unique,
            DefaultValue: field.DefaultValue,
            Searchable: field.Searchable,
            MinLength: field.MinLength,
            MaxLength: field.MaxLength,
            AllowedValues: field.AllowedValues);
}
