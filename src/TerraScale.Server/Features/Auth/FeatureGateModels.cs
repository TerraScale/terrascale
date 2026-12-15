using System.Text.Json.Serialization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetFeatureRequest
{
    public bool CreateOnly { get; init; }

    public required bool Enabled { get; init; }

    public string? TenantId { get; init => field = value ?? string.Empty; }
}

public sealed record FeatureOverride(string TenantId, bool Enabled);

public sealed record FeatureDefinition(string Key, bool Enabled, IReadOnlyList<FeatureOverride> Overrides);

public sealed record FeatureList(IReadOnlyList<FeatureDefinition> Items);

public sealed record FeatureDecision(string Key, bool Enabled, string Source);

public readonly union FeatureDecisionOutcome(FeatureDecision, SystemStorageError);

internal readonly union FeatureListOutcome(FeatureList, SystemStorageError);

internal readonly record struct FeatureChange(bool Changed);

internal readonly record struct FeatureAlreadyExists;

internal readonly union FeatureChangeOutcome(FeatureChange, FeatureAlreadyExists, SystemValidation, SystemStorageError);
