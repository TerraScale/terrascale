using TerraScale.Engine;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Features.UserPools;

internal static class PoolSchema
{
    internal const string Pool = "pool";
    internal const string Users = "users";
    internal const string Sessions = "sessions";
    internal const string Tokens = "tokens";
    internal const string Failures = "failures";
    internal const string Passkeys = "passkeys";
    internal const string Identities = "identities";
    internal const string Tenants = "tenants";
    internal const string Revocations = "revocations";
    internal const string Events = "events";
    internal const string PasskeyDomains = "passkey_domains";

    internal const string SettingsId = "settings";
    internal const string CounterId = "revocations";

    private static readonly FieldDefinition User =
        new("user_id", FieldType.Ref, Required: true, RefCollection: Users, OnDelete: OnDeleteAction.Cascade);

    internal static readonly FieldDefinition PasskeyRpId = new("rp_id", FieldType.Text, MaxLength: 253);

    internal static CreateCollectionRequest[] Collections() =>
    [
        new(Pool, CollectionMode.Schema,
            [
                new("settings", FieldType.Json),
                new("secrets", FieldType.Text),
                new("sequence", FieldType.Whole),
                new("legacy_sha1", FieldType.Whole),
                new("legacy_sha256", FieldType.Whole),
                new("legacy_sha512", FieldType.Whole),
            ], []),
        new(Users, CollectionMode.Schema,
            [
                new("email", FieldType.Text, Unique: true, MaxLength: 254),
                new("email_verified", FieldType.Bool, Required: true),
                new("email_pending", FieldType.Text, MaxLength: 254),
                new("imported", FieldType.Bool),
                new("username", FieldType.Text, Unique: true, MaxLength: 128),
                new("name", FieldType.Text, MaxLength: 200),
                new("metadata", FieldType.Json),
                new("password_hash", FieldType.Text),
                new("password_legacy", FieldType.Bool, Required: true),
                new("disabled_at", FieldType.Whole),
                new("mfa_secret", FieldType.Text),
                new("mfa_pending", FieldType.Text),
                new("mfa_step", FieldType.Whole),
                new("mfa_recovery", FieldType.Json),
                new("last_sign_in_at", FieldType.Whole),
                new("sessions_ended_at", FieldType.Whole),
                new("joined_at", FieldType.Whole, Required: true),
            ],
            [new("users_legacy", ["password_legacy"])]),
        new(Sessions, CollectionMode.Schema,
            [
                User,
                new("nonce", FieldType.Text, Required: true),
                new("generation", FieldType.Whole, Required: true),
                new("rotated_at", FieldType.Whole, Required: true),
                new("auth_at", FieldType.Whole, Required: true),
                new("used_at", FieldType.Whole, Required: true),
                new("idle_until", FieldType.Whole, Required: true),
                new("expires_at", FieldType.Whole, Required: true),
                new("methods", FieldType.Json, Required: true),
                new("client", FieldType.Json),
            ],
            [new("sessions_user", ["user_id", "auth_at"]), new("sessions_idle", ["idle_until"])]),
        new(Tokens, CollectionMode.Schema,
            [
                new("kind", FieldType.Text, Required: true, MaxLength: 24),
                new("subject", FieldType.Text, Required: true, MaxLength: 128),
                new("data", FieldType.Json, Required: true),
                new("attempts", FieldType.Whole, Required: true),
                new("expires_at", FieldType.Whole, Required: true),
            ],
            [new("tokens_subject", ["subject", "kind"]), new("tokens_expiry", ["expires_at"])]),
        new(Failures, CollectionMode.Schema,
            [
                new("count", FieldType.Whole, Required: true),
                new("since", FieldType.Whole, Required: true),
                new("locked_until", FieldType.Whole, Required: true),
            ],
            [new("failures_since", ["since"])]),
        new(Passkeys, CollectionMode.Schema,
            [
                User,
                new("credential_id", FieldType.Text, Required: true, Unique: true, MaxLength: 1400),
                new("algorithm", FieldType.Whole, Required: true),
                new("public_key", FieldType.Text, Required: true),
                new("cose", FieldType.Text, Required: true),
                new("sign_count", FieldType.Whole, Required: true),
                new("name", FieldType.Text, Required: true, MaxLength: 80),
                new("added_at", FieldType.Whole, Required: true),
                new("used_at", FieldType.Whole),
                PasskeyRpId,
            ],
            [new("passkeys_user", ["user_id"])]),
        new(Identities, CollectionMode.Schema,
            [
                User,
                new("provider", FieldType.Text, Required: true, MaxLength: 24),
                new("subject", FieldType.Text, Required: true, MaxLength: 255),
            ],
            [new("identities_subject", ["provider", "subject"], Unique: true), new("identities_user", ["user_id"])]),
        new(Tenants, CollectionMode.Schema,
            [
                User,
                new("tenant_id", FieldType.Text, Required: true, MaxLength: 128),
                new("role", FieldType.Text, MaxLength: 64),
                new("linked_at", FieldType.Whole, Required: true),
            ],
            [new("tenants_user", ["user_id", "tenant_id"], Unique: true), new("tenants_tenant", ["tenant_id", "user_id"])]),
        new(Revocations, CollectionMode.Schema,
            [
                new("sequence", FieldType.Whole, Required: true, Unique: true),
                new("session_id", FieldType.Text, Required: true, MaxLength: 40),
                new("user_id", FieldType.Text, Required: true, MaxLength: 128),
                new("reason", FieldType.Text, Required: true, MaxLength: 40),
                new("at", FieldType.Whole, Required: true),
            ],
            [new("revocations_at", ["at"])]),
        new(Events, CollectionMode.Schema,
            [
                new("type", FieldType.Text, Required: true, MaxLength: 48),
                new("user_id", FieldType.Text, MaxLength: 128),
                new("session_id", FieldType.Text, MaxLength: 40),
                new("ip", FieldType.Text, MaxLength: 64),
                new("detail", FieldType.Text, MaxLength: 200),
                new("at", FieldType.Whole, Required: true),
            ],
            [new("events_at", ["at"]), new("events_user", ["user_id", "at"])]),
        new(PasskeyDomains, CollectionMode.Schema,
            [
                new("rp_id", FieldType.Text, Required: true, Unique: true, MaxLength: 253),
                new("rp_name", FieldType.Text, Required: true, MaxLength: 80),
                new("origins", FieldType.Json, Required: true),
            ], []),
    ];
}
