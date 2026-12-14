using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class AuthPageStore(DocumentEngine engine, SocialAuthAdapter social)
{
    internal const string Collection = "auth_pages";
    private const string Project = "project_id";
    private const string Branding = "branding";
    private const string Methods = "methods";

    internal static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition(Project, FieldType.Ref, Required: true, Unique: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition(Branding, FieldType.Json, Required: true),
            new FieldDefinition(Methods, FieldType.Json, Required: true),
        ]);

    public IReadOnlyList<string> AvailableMethods(string projectId) =>
        PlatformIdentity.IsPlatformProject(projectId)
            ? [.. AuthMethods.All.Where(key => !AuthMethods.Social.Contains(key, StringComparer.Ordinal) || IsSocialConfigured(key))]
            : [AuthMethods.PasswordKey];

    internal async ValueTask<AuthPageOutcome> GetAsync(string projectId, CancellationToken cancellationToken)
    {
        var result = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, projectId, cancellationToken: cancellationToken);
        return result switch
        {
            StoredDocument row => Read(projectId, row),
            DocumentNotFound => Defaults(projectId),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<AuthBranding> BrandingAsync(string projectId, CancellationToken cancellationToken) =>
        await GetAsync(projectId, cancellationToken) switch
        {
            AuthPageSettings settings => settings.Branding,
            SystemStorageError => DefaultBranding(projectId),
        };

    public async ValueTask<AuthPageMethodOutcome> CheckPlatformMethodAsync(string method, CancellationToken cancellationToken) =>
        await GetAsync(PlatformIdentity.ProjectId, cancellationToken) switch
        {
            AuthPageSettings settings when settings.Methods.Enabled(method) => new AuthPageMethodEnabled(),
            AuthPageSettings => new AuthPageMethodDisabled(),
            SystemStorageError error => error,
        };

    public async ValueTask<IResult?> PlatformMethodBlockedAsync(string method, CancellationToken cancellationToken) =>
        await CheckPlatformMethodAsync(method, cancellationToken) switch
        {
            AuthPageMethodEnabled => null,
            AuthPageMethodDisabled => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "sign_in_method_disabled",
                $"{AuthMethods.Label(method)} sign-in is turned off."),
            SystemStorageError => RequestAuth.ErrorResult(
                StatusCodes.Status503ServiceUnavailable,
                "feature_unavailable",
                "Sign-in method availability could not be checked."),
        };

    internal async ValueTask<AuthPageChangeOutcome> SetAsync(string projectId, AuthBranding branding, AuthMethods methods, CancellationToken cancellationToken)
    {
        var normalized = branding.Normalized();
        if (Validate(projectId, normalized, methods) is { } invalid)
        {
            return invalid;
        }

        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [Project] = projectId,
            [Branding] = normalized,
            [Methods] = methods,
        });
        var result = await engine.UpsertDocumentAsync(SystemStore.SystemDb, Collection, projectId, payload, cancellationToken);
        return result switch
        {
            StoredDocument => new AuthPageChange(true),
            DocumentNotFound nf => new SystemStorageError(nf.Id),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<AuthPageChangeOutcome> ResetAsync(string projectId, CancellationToken cancellationToken)
    {
        var result = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, projectId, cancellationToken);
        return result switch
        {
            DocumentDeleted => new AuthPageChange(true),
            DocumentNotFound => new AuthPageChange(false),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal SystemValidation? Validate(string projectId, AuthBranding branding, AuthMethods methods)
    {
        if (branding.Problem() is { } problem)
        {
            return new SystemValidation(problem);
        }

        if (!methods.Password)
        {
            return new SystemValidation("Email and password sign-in must stay enabled so every account keeps a recovery path.");
        }

        var available = AvailableMethods(projectId);
        foreach (var key in methods.EnabledKeys())
        {
            if (!available.Contains(key, StringComparer.Ordinal))
            {
                return new SystemValidation(PlatformIdentity.IsPlatformProject(projectId)
                    ? $"{AuthMethods.Label(key)} is not configured on this server."
                    : $"{AuthMethods.Label(key)} sign-in is not available for app accounts yet.");
            }
        }

        return null;
    }

    private AuthPageSettings Read(string projectId, StoredDocument row)
    {
        var branding = Parse<AuthBranding>(row, Branding) ?? DefaultBranding(projectId);
        var methods = Parse<AuthMethods>(row, Methods) ?? DefaultMethods(projectId);
        var available = AvailableMethods(projectId);
        return new AuthPageSettings(projectId, true, branding, Effective(methods, available), available, row.UpdatedAt);
    }

    private AuthPageSettings Defaults(string projectId)
    {
        var available = AvailableMethods(projectId);
        return new AuthPageSettings(projectId, false, DefaultBranding(projectId), Effective(DefaultMethods(projectId), available), available, null);
    }

    private static AuthMethods Effective(AuthMethods methods, IReadOnlyList<string> available) =>
        AuthMethods.FromKeys(methods.EnabledKeys().Where(key => available.Contains(key, StringComparer.Ordinal)));

    private static AuthBranding DefaultBranding(string projectId) =>
        PlatformIdentity.IsPlatformProject(projectId) ? AuthBranding.Platform : AuthBranding.Customer;

    private static AuthMethods DefaultMethods(string projectId) =>
        PlatformIdentity.IsPlatformProject(projectId) ? AuthMethods.Platform : AuthMethods.Customer;

    private static T? Parse<T>(StoredDocument row, string field)
        where T : class
    {
        if (!row.Data.TryGetValue(field, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return element.Deserialize<T>(ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool IsSocialConfigured(string key) => social.ResolveProvider(key) switch
    {
        SocialProviderReady => true,
        SocialProviderUnsupported or SocialProviderNotConfigured => false,
    };
}
