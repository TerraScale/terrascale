using System.Text.Json.Serialization;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed record AuthPageSettings(
    string ProjectId,
    bool Customized,
    AuthBranding Branding,
    AuthMethods Methods,
    IReadOnlyList<string> AvailableMethods,
    DateTimeOffset? UpdatedAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateAuthPageRequest
{
    public required AuthBranding Branding { get; init; }

    public required AuthMethods Methods { get; init; }
}

public readonly record struct AuthPageMethodEnabled;

public readonly record struct AuthPageMethodDisabled;

public readonly union AuthPageMethodOutcome(AuthPageMethodEnabled, AuthPageMethodDisabled, SystemStorageError);

internal readonly union AuthPageOutcome(AuthPageSettings, SystemStorageError);

internal readonly record struct AuthPageChange(bool Changed);

internal readonly union AuthPageChangeOutcome(AuthPageChange, SystemValidation, SystemStorageError);
