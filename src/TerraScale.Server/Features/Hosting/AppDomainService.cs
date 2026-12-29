using TerraScale.Engine;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Identity;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppDomainService(
    AppDomainStore store,
    AppDomainRoutes domains,
    AppRoutes routes,
    AppDomainTxtLookup lookup,
    AppDomainCertificates certificates,
    AppTenants? tenants = null)
{
    internal async ValueTask<AppDomainListOutcome> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        if (await store.ListProjectAsync(projectId, cancellationToken) is not AppDomainSet set)
        {
            return AppDomainError.Storage();
        }
        var records = set.Records.OrderBy(static r => r.Host, StringComparer.Ordinal).ThenBy(static r => r.Path, StringComparer.Ordinal).ToArray();
        var claims = set.Claims.ToDictionary(static c => c.Host, StringComparer.Ordinal);
        var items = new AppDomainInfo[records.Length];
        var hosts = Enumerable.Range(0, records.Length).GroupBy(index => records[index].Host, StringComparer.Ordinal);
        await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken }, async (group, ct) =>
        {
            claims.TryGetValue(group.Key, out var claim);
            var first = records[group.First()];
            var https = await certificates.Status(Subject(first, claim?.ProjectId == projectId ? claim : null), ct);
            foreach (var index in group)
            {
                items[index] = Info(records[index], claim, https);
            }
        });
        return new AppDomainList(items);
    }

    internal async ValueTask<AppDomainInfoOutcome> CreateAsync(string projectId, CreateAppDomainRequest? request, CancellationToken cancellationToken)
    {
        if (AppDomainRules.NormalizeHost(request?.Host, out var hostError) is not { } host)
        {
            return AppDomainError.Invalid(hostError);
        }
        if (Unavailable(host) is { } unavailable)
        {
            return unavailable;
        }
        if (AppDomainRules.NormalizePath(request?.Path) is not { } path)
        {
            return AppDomainError.Invalid("Use / or a path such as /docs made of letters, digits, hyphens and underscores, with segments that do not start with an underscore.");
        }
        if (!AppOrigins.IsValidName(request?.App))
        {
            return AppDomainError.Invalid("Use the name of a hosted app in this project: lowercase letters, digits and hyphens, starting with a letter.");
        }
        string? tenantId = null;
        if (!string.IsNullOrWhiteSpace(request?.TenantId))
        {
            var validated = await ValidateTenantAsync(projectId, request.TenantId, cancellationToken).ConfigureAwait(false);
            switch (validated)
            {
                case ValidatedTenant found:
                    tenantId = found.TenantId;
                    break;
                case AppDomainError error:
                    return error;
            }
        }
        if (await store.ListProjectAsync(projectId, cancellationToken, includeClaims: false) is not AppDomainSet existing)
        {
            return AppDomainError.Storage();
        }
        if (existing.Records.Count >= AppDomainRules.MaxPerProject)
        {
            return new AppDomainError(StatusCodes.Status409Conflict, "app_domain_limit", $"A project can route at most {AppDomainRules.MaxPerProject} app domain paths. Delete one first.");
        }
        if (existing.Records.Any(r => r.Host == host && r.Path == path))
        {
            return AppDomainError.Exists();
        }
        var token = existing.Records.FirstOrDefault(r => r.Host == host)?.Token ?? AppDomainRules.NewToken();
        return await store.InsertAsync(projectId, host, path, request!.App!, token, tenantId, cancellationToken) switch
        {
            AppDomainRecord record => await CreatedAsync(record, projectId, cancellationToken),
            AppDomainError error => error,
        };
    }

    internal async ValueTask<AppDomainInfoOutcome> UpdateAsync(
        string projectId, string id, UpdateAppDomainRequest? request, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(projectId, id, cancellationToken) is not AppDomainRecord record)
        {
            return AppDomainError.Missing();
        }
        string? tenantId = null;
        if (!string.IsNullOrWhiteSpace(request?.TenantId))
        {
            var validated = await ValidateTenantAsync(projectId, request.TenantId, cancellationToken).ConfigureAwait(false);
            switch (validated)
            {
                case ValidatedTenant found:
                    tenantId = found.TenantId;
                    break;
                case AppDomainError error:
                    return error;
            }
        }
        return await store.UpdateTenantAsync(record, tenantId, cancellationToken) switch
        {
            AppDomainRecord updated => await UpdatedAsync(updated, cancellationToken),
            AppDomainError error => error,
        };
    }

    private async ValueTask<AppDomainInfoOutcome> UpdatedAsync(AppDomainRecord record, CancellationToken cancellationToken)
    {
        var claim = await store.GetClaimAsync(record.Host, cancellationToken) is AppDomainClaim current ? current : null;
        await domains.RefreshAsync(cancellationToken);
        return await DescribeAsync(record, claim, cancellationToken);
    }

    private readonly record struct ValidatedTenant(string TenantId);
    private readonly union TenantValidationOutcome(ValidatedTenant, AppDomainError);

    private async ValueTask<TenantValidationOutcome> ValidateTenantAsync(
        string projectId, string rawTenantId, CancellationToken cancellationToken)
    {
        var tenantId = rawTenantId.Trim();
        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return AppDomainError.Invalid("tenantId must be a valid tenant identifier.");
        }
        if (tenants is null)
        {
            return AppDomainError.Storage();
        }
        return await tenants.FromIdAsync(projectId, tenantId, cancellationToken).ConfigureAwait(false) switch
        {
            AppTenant found => new ValidatedTenant(found.Id),
            AppTenantMissing => new AppDomainError(StatusCodes.Status404NotFound, "tenant_not_found", "The tenant was not found in this project."),
            HostingError => AppDomainError.Storage(),
        };
    }

    private async ValueTask<AppDomainInfoOutcome> CreatedAsync(AppDomainRecord record, string projectId, CancellationToken cancellationToken)
    {
        var host = record.Host;
        var claim = await store.GetClaimAsync(host, cancellationToken) is AppDomainClaim current ? current : null;
        if (claim?.ProjectId == projectId)
        {
            await domains.RefreshAsync(cancellationToken);
        }
        return await DescribeAsync(record, claim, cancellationToken);
    }

    internal async ValueTask<AppDomainInfoOutcome> VerifyAsync(string projectId, string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(projectId, id, cancellationToken) is not AppDomainRecord record)
        {
            return AppDomainError.Missing();
        }
        if (AppDomainRules.NormalizeHost(record.Host, out var hostError) != record.Host)
        {
            return AppDomainError.Invalid(hostError);
        }
        if (Unavailable(record.Host) is { } unavailable)
        {
            return unavailable;
        }
        var name = AppDomainRules.ChallengeName(record.Host);
        var expected = AppDomainRules.RecordValue(record.Token);
        return await lookup(name, cancellationToken) switch
        {
            AppDomainTxtFound found => await VerifyValuesAsync(record, name, expected, found.Values, cancellationToken),
            AppDomainTxtFailed failed => new AppDomainError(StatusCodes.Status503ServiceUnavailable, "dns_unavailable", failed.Message),
        };
    }

    private async ValueTask<AppDomainInfoOutcome> VerifyValuesAsync(
        AppDomainRecord record, string name, string expected, IReadOnlyList<string> values, CancellationToken cancellationToken)
    {
        if (!values.Contains(expected, StringComparer.Ordinal))
        {
            var others = values.Count == 0 ? "No TXT records were found" : $"{values.Count} TXT record(s) were found, but none had the expected value";
            return new AppDomainError(
                StatusCodes.Status409Conflict,
                "app_domain_unverified",
                $"{others} at {name} on both public resolvers checked (1.1.1.1 and 8.8.8.8). Publish TXT {name} = \"{expected}\", wait for DNS to update (up to the record's TTL), then verify again.");
        }
        return await store.GetClaimAsync(record.Host, cancellationToken) switch
        {
            AppDomainNoClaim => await ClaimAsync(record, null, cancellationToken),
            AppDomainClaim claim when claim.ProjectId == record.ProjectId && claim.Token == record.Token =>
                Info(record, claim, await certificates.Verified(Subject(record, claim), cancellationToken)),
            AppDomainClaim claim when claim.ProjectId == record.ProjectId => await ClaimAsync(record, claim, cancellationToken),
            AppDomainClaim claim when values.Contains(AppDomainRules.RecordValue(claim.Token), StringComparer.Ordinal) =>
                new AppDomainError(
                    StatusCodes.Status409Conflict,
                    "app_domain_claimed",
                    $"Another project verified {record.Host} and its TXT record at {name} is still published. Remove that record, keep this project's record, then verify again to transfer the host."),
            AppDomainClaim claim => await ClaimAsync(record, claim, cancellationToken),
            AppDomainError error => error,
        };
    }

    internal async ValueTask<AppDomainWriteOutcome> DeleteAsync(string projectId, string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(projectId, id, cancellationToken) is not AppDomainRecord record)
        {
            return AppDomainError.Missing();
        }
        if (await store.DeleteAsync(record, cancellationToken) is AppDomainError deleteError)
        {
            return deleteError;
        }
        if (await store.ListProjectAsync(projectId, cancellationToken, includeClaims: false) is not AppDomainSet remaining)
        {
            await domains.RefreshAsync(cancellationToken);
            return AppDomainError.Storage();
        }
        var claim = await store.GetClaimAsync(record.Host, cancellationToken) is AppDomainClaim found ? found : null;
        if (claim?.ProjectId == projectId && !remaining.Records.Any(r => r.Host == record.Host))
        {
            if (await store.ReleaseAsync(claim, cancellationToken) is AppDomainError releaseError)
            {
                await domains.RefreshAsync(cancellationToken);
                return releaseError;
            }
            await certificates.Released(Subject(record, claim), cancellationToken);
        }
        await domains.RefreshAsync(cancellationToken);
        return new AppDomainDone();
    }

    private async ValueTask<AppDomainInfoOutcome> ClaimAsync(AppDomainRecord record, AppDomainClaim? previous, CancellationToken cancellationToken)
    {
        return await store.ClaimAsync(record.Host, record.ProjectId, record.Token, previous, cancellationToken) switch
        {
            AppDomainClaim claim => await ClaimedAsync(record, claim, previous, cancellationToken),
            AppDomainError error => error,
        };
    }

    private async ValueTask<AppDomainInfoOutcome> ClaimedAsync(
        AppDomainRecord record, AppDomainClaim claim, AppDomainClaim? previous, CancellationToken cancellationToken)
    {
        await domains.RefreshAsync(cancellationToken);
        if (previous is not null && previous.ProjectId != claim.ProjectId)
        {
            var oldSubject = new AppDomainCertificateSubject(previous.ProjectId, previous.Host, record.Path,
                record.App, record.Id, previous.Id, previous.VerifiedAt);
            await certificates.Released(oldSubject, cancellationToken);
        }
        var https = await certificates.Verified(Subject(record, claim), cancellationToken);
        return Info(record, claim, https);
    }

    private AppDomainError? Unavailable(string host)
    {
        if (routes.IsReservedZone(AppDomainRules.Zone(host)))
        {
            return AppDomainError.Invalid("TerraScale platform and generated app domains cannot be claimed by a project.");
        }
        if (routes.OperatorManages(host))
        {
            return new AppDomainError(
                StatusCodes.Status409Conflict,
                "app_domain_operator_managed",
                "The TerraScale operator already routes this host. Operator routes take precedence, so ask the operator to remove the host first.");
        }
        return null;
    }

    private async ValueTask<AppDomainInfo> DescribeAsync(AppDomainRecord record, AppDomainClaim? claim, CancellationToken cancellationToken)
    {
        var owned = claim?.ProjectId == record.ProjectId ? claim : null;
        var https = await certificates.Status(Subject(record, owned), cancellationToken);
        return Info(record, claim, https);
    }

    private AppDomainInfo Info(AppDomainRecord record, AppDomainClaim? claim, AppDomainHttps https)
    {
        var verified = claim is not null && claim.ProjectId == record.ProjectId;
        var (status, message) = routes.OperatorManages(record.Host)
            ? (AppDomainStatuses.OperatorManaged, "The TerraScale operator routes this host, and operator routes take precedence. This route is not served.")
            : verified
                ? (AppDomainStatuses.Verified, $"Ownership of {record.Host} is verified for this project. Requests to this host and path route to {record.App} once HTTPS and traffic DNS are ready.")
                : claim is not null
                    ? (AppDomainStatuses.Claimed, $"Another project verified {record.Host}. Verify with this project's TXT record after the other record is removed.")
                    : (AppDomainStatuses.Pending, $"Publish the TXT record, then verify ownership of {record.Host}.");
        return new AppDomainInfo(
            record.Id,
            record.Host,
            record.Path,
            record.App,
            status,
            message,
            AppDomainRules.Record(record.Host, record.Token),
            AppDomainRules.Instructions(record.Host, record.Path, record.Token, status),
            https,
            record.CreatedAt,
            verified ? claim!.VerifiedAt : null,
            record.TenantId);
    }

    private static AppDomainCertificateSubject Subject(AppDomainRecord record, AppDomainClaim? claim) =>
        new(record.ProjectId, record.Host, record.Path, record.App, record.Id, AppDomainRules.ClaimId(record.Host),
            claim?.ProjectId == record.ProjectId ? claim.VerifiedAt : null);
}
