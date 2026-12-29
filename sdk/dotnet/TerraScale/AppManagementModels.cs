using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record AddAppDomainRequest(string Host, string Path, string App, string? TenantId = null);

public sealed record UpdateAppDomainRequest([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? TenantId = null);

public sealed record AppDomainDnsRecord(string Type, string Name, string Value, int Ttl);

public sealed record AppDomainHttps(string Status, string Message, IReadOnlyList<AppDomainDnsRecord>? Records = null);

public sealed record AppDomainInfo(
    string Id,
    string Host,
    string Path,
    string App,
    string Status,
    string Message,
    AppDomainDnsRecord Verification,
    IReadOnlyList<string> Instructions,
    AppDomainHttps Https,
    DateTimeOffset CreatedAt,
    DateTimeOffset? VerifiedAt,
    string? TenantId = null);

public sealed record AppDomainList(IReadOnlyList<AppDomainInfo> Items);

public sealed record DeletedAppDomainResponse(string Id);

public sealed record AppSecretMetadata(
    string Name,
    string Kind,
    long Version,
    int ByteLength,
    DateTimeOffset? CertificateNotAfter,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

public sealed record AppSecretListResponse(IReadOnlyList<AppSecretMetadata> Items);

public sealed record AppSecretDeletedResponse(string Name, bool Deleted);

public sealed record PutAppSecretRequest(string Kind, string? Value = null, string? Password = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(Kind), Kind),
        (nameof(Value), SdkRedaction.Secret(Value)),
        (nameof(Password), SdkRedaction.Secret(Password)));
}

public sealed record DeployContainerRequest(string Image, long ExpectedVersion);

public sealed record RollbackContainerRequest(long ExpectedVersion, long? ToVersion = null);

public readonly union AppManagementOutcome(JsonElement, ApiFailure) : ISdkOutcome<AppManagementOutcome>
{
    static AppManagementOutcome ISdkOutcome<AppManagementOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppDomainListOutcome(AppDomainList, ApiFailure) : ISdkOutcome<AppDomainListOutcome>
{
    static AppDomainListOutcome ISdkOutcome<AppDomainListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppDomainOutcome(AppDomainInfo, ApiFailure) : ISdkOutcome<AppDomainOutcome>
{
    static AppDomainOutcome ISdkOutcome<AppDomainOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeletedAppDomainOutcome(DeletedAppDomainResponse, ApiFailure) : ISdkOutcome<DeletedAppDomainOutcome>
{
    static DeletedAppDomainOutcome ISdkOutcome<DeletedAppDomainOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppSecretListOutcome(AppSecretListResponse, ApiFailure) : ISdkOutcome<AppSecretListOutcome>
{
    static AppSecretListOutcome ISdkOutcome<AppSecretListOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AppSecretOutcome(AppSecretMetadata, ApiFailure) : ISdkOutcome<AppSecretOutcome>
{
    static AppSecretOutcome ISdkOutcome<AppSecretOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteAppSecretOutcome(AppSecretDeletedResponse, ApiFailure) : ISdkOutcome<DeleteAppSecretOutcome>
{
    static DeleteAppSecretOutcome ISdkOutcome<DeleteAppSecretOutcome>.FromFailure(ApiFailure failure) => failure;
}
