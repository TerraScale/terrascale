using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.ContainerDeployments;

internal static class ContainerReleaseState
{
    internal const string MismatchDetail = "The operator reported a different image for this release.";

    internal static string Of(LedgerRelease release, LedgerSnapshot snapshot)
    {
        var requested = snapshot.Requested?.Version == release.Version;
        if (release.ObservedState is not { } state)
        {
            return requested ? ContainerRollouts.Pending : ContainerRollouts.Superseded;
        }

        if (release.ObservedImage != release.Image || state == ContainerRollouts.Failed)
        {
            return ContainerRollouts.Failed;
        }

        return state == ContainerRollouts.Active
            ? snapshot.Active?.Version == release.Version ? ContainerRollouts.Active : ContainerRollouts.Superseded
            : requested ? ContainerRollouts.Applying : ContainerRollouts.Superseded;
    }

    internal static ContainerRelease Describe(LedgerRelease release, LedgerSnapshot snapshot) =>
        new(
            release.Version,
            release.Image,
            release.Kind,
            release.RollbackOf,
            release.RequestedAt,
            Of(release, snapshot),
            release.ObservedState is not null && release.ObservedImage != release.Image ? MismatchDetail : release.Detail,
            release.ObservedAt);
}

public sealed partial class ContainerReleases
{
    internal const string IdempotencyHeader = "Idempotency-Key";

    private readonly ContainerAllowlist allowlist;
    private readonly ContainerLedger ledger;
    private readonly ServerConfig config;
    private readonly TimeProvider time;
    internal ContainerRegistry? Registry { get; }

    internal ContainerReleases(ContainerAllowlist allowlist, ContainerLedger ledger, ServerConfig config, TimeProvider time, ContainerRegistry? registry)
    {
        this.allowlist = allowlist;
        this.ledger = ledger;
        this.config = config;
        this.time = time;
        Registry = registry;
    }

    internal async ValueTask<ContainerListOutcome> ListAsync(string projectId, CancellationToken cancellationToken) =>
        allowlist.Current() switch
        {
            AllowedContainers allowed => await ListAsync(allowed.For(projectId), cancellationToken),
            ContainerError error => error,
        };

    private async ValueTask<ContainerListOutcome> ListAsync(IReadOnlyList<AllowedContainer> entries, CancellationToken cancellationToken)
    {
        var services = new List<ContainerService>(entries.Count);
        foreach (var entry in entries)
        {
            if (!IsLocal(entry))
            {
                services.Add(new ContainerService(entry.Service, entry.Region, entry.Repository, 0, null, null, ContainerRollouts.None, entry.Digests));
                continue;
            }

            switch (await ledger.ReadAsync(entry.ProjectId, entry.Service, cancellationToken))
            {
                case LedgerSnapshot snapshot:
                    var detail = Detail(entry, snapshot);
                    services.Add(new ContainerService(detail.Service, detail.Region, detail.Repository, detail.Version,
                        detail.Requested, detail.Active, detail.Rollout, detail.Digests));
                    break;
                case ContainerError error:
                    return error;
            }
        }

        return new ContainerServiceList(services);
    }

    internal async ValueTask<ContainerDetailOutcome> GetAsync(string projectId, string service, bool includeRegistry, CancellationToken cancellationToken) =>
        Resolve(projectId, service) switch
        {
            AllowedContainer entry => await ledger.ReadAsync(projectId, entry.Service, cancellationToken) switch
            {
                LedgerSnapshot snapshot => Detail(entry, snapshot) with { Registry = includeRegistry ? Registry?.Open(entry)?.Summary(time.GetUtcNow()) : null },
                ContainerError error => error,
            },
            ContainerError error => error,
        };

    internal async ValueTask<ContainerReleaseOutcome> DeployAsync(
        string projectId,
        string service,
        string? idempotencyKey,
        ContainerDeployRequest request,
        CancellationToken cancellationToken) =>
        Resolve(projectId, service) switch
        {
            AllowedContainer entry when !IsPinnedImage(entry.Repository, request.Image ?? string.Empty) => ContainerError.Invalid(
                $"Use an image of {entry.Repository} pinned by digest, such as {entry.Repository}@sha256:<64 hex characters>."),
            AllowedContainer entry when !entry.Permits(request.Image![(entry.Repository.Length + 1)..]) => ContainerError.Invalid(
                $"Use one of the digests approved for this service: {string.Join(", ", entry.Digests!)}."),
            AllowedContainer entry when Registry?.Open(entry) is { } repo && !repo.HasManifest(request.Image![(entry.Repository.Length + 1)..]) =>
                ContainerError.Invalid("Push the image to this service’s registry before requesting deployment."),
            AllowedContainer entry => await SubmitAsync(entry, idempotencyKey, request.ExpectedVersion,
                $"deploy\n{request.Image}", new DeployIntent(request.Image ?? string.Empty), cancellationToken),
            ContainerError error => error,
        };

    internal async ValueTask<ContainerReleaseOutcome> RollbackAsync(
        string projectId,
        string service,
        string? idempotencyKey,
        ContainerRollbackRequest request,
        CancellationToken cancellationToken) =>
        Resolve(projectId, service) switch
        {
            AllowedContainer when request.ToVersion is <= 0 => ContainerError.Invalid("toVersion must be a positive release version."),
            AllowedContainer entry => await SubmitAsync(entry, idempotencyKey, request.ExpectedVersion,
                $"rollback\n{request.ToVersion}", new RollbackIntent(request.ToVersion, entry, Registry?.Open(entry)), cancellationToken),
            ContainerError error => error,
        };

    internal static bool IsPinnedImage(string repository, string image) =>
        image.Length == repository.Length + 72
        && image.StartsWith(repository, StringComparison.Ordinal)
        && DigestPattern().IsMatch(image.AsSpan(repository.Length));

    private async ValueTask<ContainerReleaseOutcome> SubmitAsync(
        AllowedContainer entry,
        string? idempotencyKey,
        long expectedVersion,
        string fingerprintSource,
        LedgerIntent intent,
        CancellationToken cancellationToken)
    {
        if (idempotencyKey is null || !IdempotencyPattern().IsMatch(idempotencyKey))
        {
            return ContainerError.Invalid($"Send an {IdempotencyHeader} header of 8 to 128 letters, digits, '.', '_', ':' or '-'.");
        }

        if (expectedVersion < 0)
        {
            return ContainerError.Invalid("expectedVersion must be 0 or a release version.");
        }

        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{fingerprintSource}\n{expectedVersion}")));
        var request = new LedgerRequest(entry.ProjectId, entry.Service, idempotencyKey, fingerprint, expectedVersion, time.GetUtcNow(), intent);
        return await ledger.RequestAsync(request, cancellationToken) switch
        {
            LedgerWritten written => await ledger.ReadAsync(entry.ProjectId, entry.Service, cancellationToken) switch
            {
                LedgerSnapshot snapshot => new ContainerReleaseAccepted(Detail(entry, snapshot), written.Version, written.Replayed),
                ContainerError error => error,
            },
            ContainerError error => error,
        };
    }

    internal AllowlistLookup Resolve(string projectId, string service) => allowlist.Current() switch
    {
        AllowedContainers allowed => allowed.Find(projectId, service) switch
        {
            { } entry when IsLocal(entry) => entry,
            { } entry => ContainerError.Conflict("wrong_region", $"Manage this container service through the {entry.Region} region."),
            null => ContainerError.Missing(),
        },
        ContainerError error => error,
    };

    private bool IsLocal(AllowedContainer entry) =>
        string.Equals(entry.Region, config.Region, StringComparison.OrdinalIgnoreCase);

    private static ContainerServiceDetail Detail(AllowedContainer entry, LedgerSnapshot snapshot)
    {
        var releases = snapshot.Recent.Select(release => ContainerReleaseState.Describe(release, snapshot)).ToArray();
        var requested = releases.Length == 0 ? null : releases[0];
        var active = snapshot.Active is { } current ? ContainerReleaseState.Describe(current, snapshot) : null;
        return new ContainerServiceDetail(entry.Service, entry.Region, entry.Repository, snapshot.Version, requested, active,
            requested?.State ?? ContainerRollouts.None, releases, entry.Digests);
    }

    [GeneratedRegex("^@sha256:[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    [GeneratedRegex("^[A-Za-z0-9._:-]{8,128}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyPattern();
}

internal readonly union AllowlistLookup(AllowedContainer, ContainerError);
