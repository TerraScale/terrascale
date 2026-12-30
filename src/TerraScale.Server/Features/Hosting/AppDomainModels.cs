using System.ComponentModel;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

public sealed record CreateAppDomainRequest(
    [property: Description("Hostname you control, such as app.example.com, or a one-label wildcard such as *.example.com.")] string? Host,
    [property: Description("Mount path on the host. Use / for the whole host or a prefix such as /docs.")] string? Path,
    [property: Description("Name of the project's hosted app that serves this route.")] string? App,
    [property: Description("Optional ID of a tenant in this project to bind this domain route to.")] string? TenantId = null);

public sealed record UpdateAppDomainRequest(
    [property: Description("ID of a tenant in this project to bind this domain route to, or null to unlink.")] string? TenantId = null);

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

public static class AppDomainStatuses
{
    public const string Pending = "pending_verification";
    public const string Verified = "verified";
    public const string Claimed = "claimed_by_another_project";
    public const string OperatorManaged = "operator_managed";
}

public static class AppDomainHttpsStatuses
{
    public const string NotManaged = "not_managed";
    public const string NotVerified = "awaiting_verification";
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

internal sealed record AppDomainRecord(
    string Id,
    string ProjectId,
    string Host,
    string Path,
    string App,
    string Token,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? TenantId = null);

internal sealed record AppDomainClaim(
    string Id,
    string Host,
    string ProjectId,
    string Token,
    DateTimeOffset VerifiedAt,
    DateTimeOffset UpdatedAt);

internal sealed record AppDomainSet(IReadOnlyList<AppDomainRecord> Records, IReadOnlyList<AppDomainClaim> Claims);

internal readonly record struct AppDomainTxtFound(IReadOnlyList<string> Values);

internal readonly record struct AppDomainTxtFailed(string Message);

internal readonly union AppDomainTxtOutcome(AppDomainTxtFound, AppDomainTxtFailed);

internal delegate ValueTask<AppDomainTxtOutcome> AppDomainTxtLookup(string name, CancellationToken cancellationToken);

internal sealed record AppDomainCertificateSubject(
    string ProjectId,
    string Host,
    string Path,
    string App,
    string RouteId,
    string ClaimId,
    DateTimeOffset? VerifiedAt);

internal sealed record AppDomainCertificates(
    Func<AppDomainCertificateSubject, CancellationToken, ValueTask<AppDomainHttps>> Status,
    Func<AppDomainCertificateSubject, CancellationToken, ValueTask<AppDomainHttps>> Verified,
    Func<AppDomainCertificateSubject, CancellationToken, ValueTask> Released)
{
    internal static AppDomainCertificates NotManaged { get; } = new(
        static (subject, _) => ValueTask.FromResult(Manual(subject)),
        static (subject, _) => ValueTask.FromResult(Manual(subject)),
        static (_, _) => ValueTask.CompletedTask);

    private static AppDomainHttps Manual(AppDomainCertificateSubject subject) =>
        subject.VerifiedAt is null
            ? new AppDomainHttps(
                AppDomainHttpsStatuses.NotVerified,
                "HTTPS is not provisioned until ownership is verified.")
            : new AppDomainHttps(
                AppDomainHttpsStatuses.NotManaged,
                $"Ownership is verified, but this server does not issue HTTPS certificates for custom domains. Requests for {subject.Host} work only after your edge or proxy terminates HTTPS for it and forwards the original Host header and full path to TerraScale.");
}

internal readonly record struct AppDomainError(int Status, string Code, string Message)
{
    internal static AppDomainError Invalid(string message) => new(StatusCodes.Status400BadRequest, "invalid_app_domain", message);

    internal static AppDomainError Missing() => new(StatusCodes.Status404NotFound, "app_domain_not_found", "The app domain was not found in this project.");

    internal static AppDomainError Exists() => new(StatusCodes.Status409Conflict, "app_domain_exists", "This project already routes that host and path.");

    internal static AppDomainError Changed() => new(StatusCodes.Status409Conflict, "app_domain_conflict", "The app domain changed. Refresh and try again.");

    internal static AppDomainError Storage() => new(StatusCodes.Status503ServiceUnavailable, "app_domain_storage_unavailable", "App domain storage is unavailable.");
}

internal readonly union AppDomainRecordOutcome(AppDomainRecord, AppDomainError);

internal readonly union AppDomainClaimOutcome(AppDomainClaim, AppDomainError);

internal readonly record struct AppDomainNoClaim;

internal readonly union AppDomainClaimLookup(AppDomainClaim, AppDomainNoClaim, AppDomainError);

internal readonly union AppDomainSetOutcome(AppDomainSet, AppDomainError);

internal readonly record struct AppDomainDone;

internal readonly union AppDomainWriteOutcome(AppDomainDone, AppDomainError);

internal readonly union AppDomainInfoOutcome(AppDomainInfo, AppDomainError);

internal readonly union AppDomainListOutcome(AppDomainList, AppDomainError);
