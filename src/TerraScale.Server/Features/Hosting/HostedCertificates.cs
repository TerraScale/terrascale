using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class CloudflareCustomHostnames
{
    internal async ValueTask<CustomHostnameOutcome> InspectAsync(CustomHostnameClaim claim, CancellationToken ct)
    {
        if (settings is null)
        {
            return Manual;
        }
        if (Validate(settings, claim) is { } rejected)
        {
            return rejected;
        }
        return await FindAsync(settings, claim.Domain.Hostname, ct) switch
        {
            FoundHostname found => Owned(settings, claim, found.Record),
            ProviderFailure failure => failure.Outcome,
            NoHostname => new CustomHostnameMissing(""),
        };
    }
}

internal sealed partial class HostedCertificates(CloudflareCustomHostnames provider, ILogger<HostedCertificates> logger) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 4096 });

    internal AppDomainCertificates Create() => provider.IsEnabled
        ? new((subject, ct) => ResolveAsync(subject, false, ct), (subject, ct) => ResolveAsync(subject, true, ct), ReleaseAsync)
        : AppDomainCertificates.NotManaged;

    private static CustomHostnameClaim? Claim(AppDomainCertificateSubject subject)
    {
        if (subject.VerifiedAt is not { } verifiedAt || subject.Host.StartsWith("*.", StringComparison.Ordinal))
        {
            return null;
        }
        var domain = new VerifiedProjectDomain(subject.ProjectId, subject.Host, subject.ClaimId, verifiedAt);
        var fingerprint = FormattableString.Invariant($"{subject.ProjectId}\n{subject.Host}\n{subject.ClaimId}");
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)));
        return new CustomHostnameClaim(domain, subject.App, id);
    }

    private async ValueTask<AppDomainHttps> ResolveAsync(AppDomainCertificateSubject subject, bool provision, CancellationToken ct)
    {
        if (Claim(subject) is not { } claim)
        {
            return subject.VerifiedAt is null
                ? await AppDomainCertificates.NotManaged.Status(subject, ct)
                : new AppDomainHttps(AppDomainHttpsStatuses.NotManaged, "Provision a wildcard certificate and edge routing separately.");
        }
        if (!provision && cache.TryGetValue(claim.ClaimId, out AppDomainHttps? previous) && previous is not null)
        {
            return previous;
        }
        var outcome = provision ? await provider.ProvisionAsync(claim, ct) : await provider.InspectAsync(claim, ct);
        AppDomainHttps result = outcome switch
        {
            CustomHostnameStatus status => Describe(status),
            CustomHostnameRejected error => new(AppDomainHttpsStatuses.Failed, error.Message),
            CustomHostnameConflict conflict => new(AppDomainHttpsStatuses.Failed, conflict.Message),
            CustomHostnameManual manual => new(AppDomainHttpsStatuses.NotManaged, manual.Message),
            CustomHostnameUnavailable unavailable => new(AppDomainHttpsStatuses.Pending, unavailable.Message),
            CustomHostnameMissing => new(AppDomainHttpsStatuses.Pending, "Verify this hostname again to request its certificate."),
        };
        return cache.Set(claim.ClaimId, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30) });
    }

    private static AppDomainHttps Describe(CustomHostnameStatus status)
    {
        var records = status.Records.Select(static record =>
            new AppDomainDnsRecord(record.Type, record.Name, record.Value, AppDomainRules.RecordTtl)).ToArray();
        return status.Phase switch
        {
            CustomHostnamePhase.Active => new(AppDomainHttpsStatuses.Ready, "The provider reports active HTTPS. Confirm edge routing before sending traffic.", records),
            CustomHostnamePhase.Pending => new(AppDomainHttpsStatuses.Pending, "Publish the requested DNS records and check again.", records),
            CustomHostnamePhase.Stalled => new(AppDomainHttpsStatuses.Failed, Explain(status,
                "The certificate provider stopped checking this hostname. Check that DNS has the requested records, wait a minute, then verify the hostname again to start a new check."), records),
            CustomHostnamePhase.Deleted => new(AppDomainHttpsStatuses.Failed, Explain(status,
                "The certificate provider is removing this hostname or its certificate. If HTTPS still does not work in a few minutes, delete this domain and add it again."), records),
            _ => new(AppDomainHttpsStatuses.Failed, "The certificate provider could not activate this hostname. Check the DNS records and provider status.", records),
        };
    }

    private static string Explain(CustomHostnameStatus status, string next) =>
        status.Errors.Count == 0 ? next : $"{next} The provider reported: {string.Join(" ", status.Errors)}";

    private async ValueTask ReleaseAsync(AppDomainCertificateSubject subject, CancellationToken ct)
    {
        if (Claim(subject) is not { } claim)
        {
            return;
        }
        cache.Remove(claim.ClaimId);
        if (await provider.RemoveAsync(claim, null, ct) is not CustomHostnameRemoved)
        {
            CleanupPending(logger, subject.Host);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom hostname cleanup requires operator review for {Host}.")]
    private static partial void CleanupPending(ILogger logger, string host);

    public void Dispose() => cache.Dispose();
}
