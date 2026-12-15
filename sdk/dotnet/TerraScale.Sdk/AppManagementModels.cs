using System.Text.Json;

namespace TerraScale.Sdk;

public sealed record AddAppDomainRequest(string Host, string Path, string App);

public sealed record DeployContainerRequest(string Image, long ExpectedVersion);

public sealed record RollbackContainerRequest(long ExpectedVersion, long? ToVersion = null);

public readonly union AppManagementOutcome(JsonElement, ApiFailure) : ISdkOutcome<AppManagementOutcome>
{
    static AppManagementOutcome ISdkOutcome<AppManagementOutcome>.FromFailure(ApiFailure failure) => failure;
}
