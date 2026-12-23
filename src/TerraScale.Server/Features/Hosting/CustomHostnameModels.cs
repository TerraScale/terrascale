namespace TerraScale.Server.Features.Hosting;

internal sealed record VerifiedProjectDomain(string ProjectId, string Hostname, string VerificationId, DateTimeOffset VerifiedAt);

internal sealed record CustomHostnameClaim(VerifiedProjectDomain Domain, string App, string ClaimId);

internal enum CustomHostnamePhase
{
    Pending,
    Active,
    Stalled,
    Blocked,
    Deleted,
}

internal enum CustomHostnameRecordPurpose
{
    Routing,
    Ownership,
    Certificate,
}

internal sealed record CustomHostnameDnsRecord(CustomHostnameRecordPurpose Purpose, string Type, string Name, string Value);

internal sealed record CustomHostnameStatus(
    string ProviderId,
    string Hostname,
    CustomHostnamePhase Phase,
    string HostnameState,
    string CertificateState,
    IReadOnlyList<CustomHostnameDnsRecord> Records,
    IReadOnlyList<string> Errors,
    TimeSpan? CheckAgainAfter);

internal sealed record CustomHostnameManual(string Message);

internal sealed record CustomHostnameRejected(string Code, string Message);

internal sealed record CustomHostnameConflict(string Message);

internal sealed record CustomHostnameUnavailable(string Message, TimeSpan? RetryAfter);

internal sealed record CustomHostnameMissing(string ProviderId);

internal sealed record CustomHostnameRemoved(string? ProviderId);

internal readonly union CustomHostnameOutcome(
    CustomHostnameStatus,
    CustomHostnameManual,
    CustomHostnameRejected,
    CustomHostnameConflict,
    CustomHostnameUnavailable,
    CustomHostnameMissing);

internal readonly union CustomHostnameRemoval(
    CustomHostnameRemoved,
    CustomHostnameManual,
    CustomHostnameRejected,
    CustomHostnameConflict,
    CustomHostnameUnavailable);

internal sealed record CustomHostnameSettings(
    string ZoneId,
    string ZoneName,
    string Target,
    string ApiToken,
    Uri ApiBase,
    bool ClaimMetadata,
    string MinTlsVersion,
    int SecondsBetweenChecks,
    IReadOnlyList<string> ReservedDomains);
