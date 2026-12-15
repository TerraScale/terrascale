using System.Text.Json.Serialization;

namespace TerraScale.Server.Features.ContainerDeployments;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContainerDeployRequest
{
    public required string? Image { get; init; }

    public required long ExpectedVersion { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContainerRollbackRequest
{
    public required long ExpectedVersion { get; init; }

    public long? ToVersion { get; init; }
}

public sealed record ContainerRelease(
    long Version,
    string Image,
    string Kind,
    long? RollbackOf,
    DateTimeOffset RequestedAt,
    string State,
    string? Detail,
    DateTimeOffset? ObservedAt);

public sealed record ContainerService(
    string Service,
    string Region,
    string Repository,
    long Version,
    ContainerRelease? Requested,
    ContainerRelease? Active,
    string Rollout,
    IReadOnlyList<string>? Digests);

public sealed record ContainerServiceDetail(
    string Service,
    string Region,
    string Repository,
    long Version,
    ContainerRelease? Requested,
    ContainerRelease? Active,
    string Rollout,
    IReadOnlyList<ContainerRelease> Releases,
    IReadOnlyList<string>? Digests)
{
    public RegistrySummary? Registry { get; init; }
}

public sealed record ContainerServiceList(IReadOnlyList<ContainerService> Services);

public sealed record ContainerReleaseAccepted(ContainerServiceDetail Service, long Version, bool Replayed);

public readonly record struct ContainerError(int Status, string Code, string Message)
{
    internal static ContainerError Disabled() =>
        new(StatusCodes.Status503ServiceUnavailable, "containers_disabled", "Container deployments are disabled.");

    internal static ContainerError Unavailable(string message) =>
        new(StatusCodes.Status503ServiceUnavailable, "containers_unavailable", message);

    internal static ContainerError Missing() =>
        new(StatusCodes.Status404NotFound, "container_service_not_found", "This project has no container service with that name.");

    internal static ContainerError Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "validation_error", message);

    internal static ContainerError Conflict(string code, string message) =>
        new(StatusCodes.Status409Conflict, code, message);

    internal static ContainerError Storage() =>
        new(StatusCodes.Status503ServiceUnavailable, "containers_unavailable", "The container release ledger is unavailable.");
}

public readonly union ContainerListOutcome(ContainerServiceList, ContainerError);

public readonly union ContainerDetailOutcome(ContainerServiceDetail, ContainerError);

public readonly union ContainerReleaseOutcome(ContainerReleaseAccepted, ContainerError);

public static class ContainerRollouts
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Applying = "applying";
    public const string Active = "active";
    public const string Failed = "failed";
    public const string Superseded = "superseded";
}

public static class ContainerReleaseKinds
{
    public const string Deploy = "deploy";
    public const string Rollback = "rollback";
}
