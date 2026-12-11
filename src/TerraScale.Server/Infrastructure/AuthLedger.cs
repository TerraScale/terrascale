using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public enum RedemptionKind
{
    AuthCode,
    RefreshToken,
    PasswordReset,
    EmailVerification,
    ProjectInvite,
    MfaChallenge,
    MfaFactor,
    SocialState,
    Consent,
    EmailLoginCode,
    MagicLink,
    EmailChange,
    PasskeyChallenge,
}

public readonly record struct Redemption(
    RedemptionKind Kind,
    string TokenHash,
    string UserId,
    string Result,
    string? Detail,
    DateTimeOffset TokenExpiresAt);

public readonly union LedgerDenyOutcome(bool, SystemStorageError);

public readonly union LedgerIdsOutcome(IReadOnlySet<string>, SystemStorageError);

public readonly record struct NoGrantCredential;

public readonly record struct GrantFingerprint(string Fingerprint);

public readonly record struct BoundGrantFingerprint(string TokenId, string Bound);

public readonly union GrantCredential(NoGrantCredential, GrantFingerprint, BoundGrantFingerprint);

public sealed partial class AuthLedger(
    DocumentEngine engine,
    CryptoService crypto,
    ServerConfig config,
    TimeProvider timeProvider) : IServerInitializer
{
    public const string Collection = "auth_ledger";

    public static readonly TimeSpan ReplayWindow = TimeSpan.FromDays(30);

    internal const string SessionPrefix = "s_";
    internal const string UserPrefix = "u_";
    internal const string FamilyPrefix = "f_";
    internal const string MembershipPrefix = "m_";
    internal const string RedemptionPrefix = "r_";
    internal const string IssuerPrefix = "i_";
    internal const string DeletedPrefix = "d_";
    public const string WebhookPrefix = "w_";

    private const string SystemDb = SystemStore.SystemDb;
    private const string KindField = "kind";
    private const string SubjectField = "subject";
    private const string UserIdField = "user_id";
    private const string NodeField = "node";
    private const string CutoffField = "cutoff_hlc";
    private const string KeepField = "keep";
    private const string RetiredField = "retired";
    private const string ResultField = "result";
    private const string DetailField = "detail";
    private const string ExpiresAtField = "expires_at";
    private const string CreatedAtField = "created_at";
    private const string SessionKind = "session";
    private const string UserKind = "user";
    private const string FamilyKind = "family";
    private const string MembershipKind = "member";
    private const string IssuerKind = "issuer";
    private const string DeletedKind = "deleted";
    private const string WebhookKind = "webhook";
    private const string RedemptionKindPrefix = "redeem_";
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int DenyRowLimit = 64;

    private static readonly TimeSpan CredentialLifetime = TimeSpan.FromDays(30);

    public static readonly DateTimeOffset NeverExpires = new(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] KindCodes = ["c", "t", "p", "v", "i", "m", "o", "s", "n", "l", "k", "e", "w"];

    int IServerInitializer.Order => 5;

    public string NodeId => engine.NodeId;

    public long NextHlc() => engine.Clock.Next();

    public string? CredentialFingerprint(string? passwordHash) =>
        passwordHash is { Length: > 0 } hash ? crypto.HashToken("credential:" + hash) : null;

    public string TokenKey(string purpose, string value) => crypto.HashToken(purpose + ":" + value);

    public string BindCredential(string tokenId, string? credentialFingerprint) =>
        crypto.HashToken("cfp|" + tokenId + "|" + (credentialFingerprint ?? string.Empty));

    public static long IssuedHlc(StoredDocument document, string field)
    {
        ArgumentNullException.ThrowIfNull(document);
        return SystemDocuments.ReadLong(document, field) is > 0 and var stamped
            ? stamped
            : document.CreatedAt.ToUnixTimeMilliseconds() << 16;
    }

    public TransactionOperation DenySession(string sessionId, string userId, DateTimeOffset sessionExpiresAt) =>
        Row(SessionPrefix + sessionId, SessionKind, sessionId, userId, Later(sessionExpiresAt).Add(ReplayWindow), []);

    public TransactionOperation DenyFamily(string familyKey, string userId) =>
        Row(FamilyPrefix + familyKey, FamilyKind, familyKey, userId, Now().Add(config.Oidc.RefreshTokenLifetime).Add(ReplayWindow), []);

    public TransactionOperation DenyClient(string clientId) =>
        Row(FamilyPrefix + ClientFamilyKey(clientId), FamilyKind, ClientFamilyKey(clientId), null, NeverExpires, []);

    public TransactionOperation RecordDeletion(string userId) =>
        Row(DeletedPrefix + userId, DeletedKind, userId, userId, NeverExpires, []);

    public TransactionOperation DenyMembership(string grant, string userId) =>
        Row(MembershipPrefix + grant, MembershipKind, grant, userId, NeverExpires, []);

    public TransactionOperation DenyWebhook(string webhookId) =>
        Row(WebhookPrefix + webhookId, WebhookKind, webhookId, null, NeverExpires, []);

    public TransactionOperation CutUserCredentials(string userId, string? keepSessionId, string? retiredFingerprint, string? idSeed = null)
    {
        var cutoff = NextHlc();
        var seed = idSeed ?? string.Join('|', userId, cutoff.ToString(CultureInfo.InvariantCulture), NodeId, keepSessionId ?? string.Empty, retiredFingerprint ?? string.Empty);
        return Row(
            UserPrefix + ShortHash(seed, 40),
            UserKind,
            userId,
            userId,
            Now().Add(CredentialLifetime).Add(ReplayWindow),
            [
                (CutoffField, cutoff),
                (KeepField, keepSessionId),
                (RetiredField, retiredFingerprint),
            ]);
    }

    public TransactionOperation Redeem(Redemption redemption) =>
        Row(
            RedemptionId(redemption.Kind, redemption.TokenHash, NodeId),
            RedemptionKindPrefix + KindCode(redemption.Kind),
            redemption.TokenHash,
            redemption.UserId,
            Later(redemption.TokenExpiresAt),
            [
                (ResultField, redemption.Result),
                (DetailField, redemption.Detail),
            ]) with { Op = TransactionOpKind.Create };

    private TransactionOperation ReplayMarker(Redemption redemption) =>
        Row(
            RedemptionPrefix + KindCode(redemption.Kind) + "_" + redemption.TokenHash + "_" + ShortHash(NodeId + "|replay", 16),
            RedemptionKindPrefix + KindCode(redemption.Kind),
            redemption.TokenHash,
            redemption.UserId,
            Later(redemption.TokenExpiresAt),
            [
                (ResultField, string.Empty),
                (DetailField, redemption.Kind == RedemptionKind.PasswordReset ? null : redemption.Detail),
            ]);

    public async ValueTask<SystemStorageError?> WriteAsync(IReadOnlyList<TransactionOperation> operations, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0)
        {
            return null;
        }

        var committed = await engine.ExecuteTransactionAsync(SystemDb, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => null,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemDb, Definition(), cancellationToken);
        var failure = created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => v.Message,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            return new StartupFailed(nameof(AuthLedger), failure);
        }

        if (await DeclareIssuerAsync(cancellationToken) is { } declareFailure)
        {
            return new StartupFailed(nameof(AuthLedger), declareFailure.Message);
        }

        _ = await EvaluateIssuerAsync(cancellationToken);
        return new StartupReady();
    }

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition(KindField, FieldType.Text, Required: true),
            new FieldDefinition(SubjectField, FieldType.Text, Required: true),
            new FieldDefinition(UserIdField, FieldType.Text),
            new FieldDefinition(NodeField, FieldType.Text, Required: true),
            new FieldDefinition(CutoffField, FieldType.Whole),
            new FieldDefinition(KeepField, FieldType.Text),
            new FieldDefinition(RetiredField, FieldType.Text),
            new FieldDefinition(ResultField, FieldType.Text),
            new FieldDefinition(DetailField, FieldType.Text),
            new FieldDefinition(ExpiresAtField, FieldType.DateTime, Required: true),
            new FieldDefinition(CreatedAtField, FieldType.DateTime, Required: true),
        ],
        [
            new IndexDefinition("auth_ledger_subject", [SubjectField]),
            new IndexDefinition("auth_ledger_expiry", [ExpiresAtField]),
        ]);

    private TransactionOperation Row(
        string id,
        string kind,
        string subject,
        string? userId,
        DateTimeOffset expiresAt,
        IReadOnlyList<(string Field, object? Value)> extra)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [KindField] = kind,
            [SubjectField] = subject,
            [NodeField] = NodeId,
            [ExpiresAtField] = SystemDocuments.Timestamp(expiresAt),
            [CreatedAtField] = SystemDocuments.Timestamp(Now()),
        };
        if (userId is not null)
        {
            values[UserIdField] = userId;
        }

        foreach (var (field, value) in extra)
        {
            if (value is not null)
            {
                values[field] = value;
            }
        }

        return new TransactionOperation(TransactionOpKind.Upsert, Collection, id, SystemDocuments.BuildJson(values));
    }

    private static string RedemptionId(RedemptionKind kind, string tokenHash, string nodeId) =>
        RedemptionPrefix + KindCode(kind) + "_" + tokenHash + "_" + ShortHash(nodeId, 16);

    internal const string ClientFamilyKeyPrefix = "client_";

    private static string ClientFamilyKey(string clientId) => ClientFamilyKeyPrefix + clientId;

    private static string KindCode(RedemptionKind kind) => KindCodes[(int)kind];

    private static RedemptionKind? ParseKindCode(string? code) =>
        Array.IndexOf(KindCodes, code) is >= 0 and var index ? (RedemptionKind)index : null;

    internal static string? RedemptionTokenHash(string docId)
    {
        if (!docId.StartsWith(RedemptionPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = docId.Split('_');
        return parts.Length == 4 && parts[2].Length == 64 ? parts[2] : null;
    }

    private static string ShortHash(string value, int length) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..length];

    private DateTimeOffset Now() => timeProvider.GetUtcNow();

    private DateTimeOffset Later(DateTimeOffset instant)
    {
        var now = Now();
        return instant > now ? instant : now;
    }

    private static string EngineTimestamp(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture);

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static FilterNode And(params FilterNode[] children) => new(FilterOperator.And, Children: children);

    private static FilterNode Or(params FilterNode[] children) => new(FilterOperator.Or, Children: children);

    private static FilterNode IdIn(IEnumerable<string> ids) =>
        new(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids.ToArray(), ServerJson.Options));

    private static FilterNode AtLeast(string field, long value) =>
        new(FilterOperator.Gte, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private ValueTask<LedgerRowsOutcome> QueryAsync(FilterNode filter, int limit, CancellationToken cancellationToken) =>
        QueryAsync(filter, limit, null, cancellationToken);

    private async ValueTask<LedgerRowsOutcome> QueryAsync(FilterNode filter, int limit, IReadOnlyList<SortSpec>? sort, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, Collection, new QueryRequest(Where: filter, Sort: sort, Limit: limit, IncludeTotal: false), cancellationToken);
        return found switch
        {
            QueryResponse response => (LedgerRowsOutcome)response.Items,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private readonly union LedgerRowsOutcome(IReadOnlyList<StoredDocument>, SystemStorageError);
}
