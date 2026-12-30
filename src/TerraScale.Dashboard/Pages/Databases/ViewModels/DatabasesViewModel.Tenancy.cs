using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel
{
    private static readonly TenantTypeDefinition PersonType = new("person", "Person", [new TenantFieldDefinition("email", "email")], [new TenantDatabaseSpec("main")]);

    private static readonly TenantTypeDefinition OrganizationType = new("organization", "Organization", [new TenantFieldDefinition("domain", "text")], [new TenantDatabaseSpec("main")]);

    public static async ValueTask<DatabaseCommandOutcome> SetTenancyAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        TenancyOptInInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var tenancy = sdk.Tenancy(projectId);
        return await tenancy.GetSettingsAsync(cancellationToken) switch
        {
            TenancySettings current => await SaveSettingsAsync(
                tenancy,
                selectedDatabase,
                OptIn(current, input),
                input.Enabled ? "Tenants enabled" : "Tenants turned off",
                input.Enabled
                    ? "Tenant types and per-tenant databases are ready to configure."
                    : "Existing tenant databases stay available. New tenants cannot be added until you turn tenants on again.",
                null,
                cancellationToken),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> SaveTenantTypeAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        TenantTypeInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var key = input.Key.Trim().ToLowerInvariant();
        var label = input.Label.Trim();
        if (!TenancyForms.IsKey(key))
        {
            return new DatabaseValidationFailed($"Type keys start with a lowercase letter and use a-z, 0-9 or _ (up to {TenancyForms.MaxKeyLength} characters).");
        }

        if (label.Length is 0 or > TenancyForms.MaxLabelLength)
        {
            return new DatabaseValidationFailed($"Give the type a label of up to {TenancyForms.MaxLabelLength} characters.");
        }

        return TenancyForms.ParseFields(input.FieldsRaw) switch
        {
            IReadOnlyList<TenantFieldDefinition> fields => TenancyForms.ParseDatabases(input.DatabasesRaw) switch
            {
                IReadOnlyList<TenantDatabaseSpec> databases => await UpsertTypeAsync(
                    sdk.Tenancy(projectId),
                    selectedDatabase,
                    input.OriginalKey.Trim(),
                    new TenantTypeDefinition(key, label, fields, databases),
                    cancellationToken),
                DatabaseValidationFailed invalid => invalid,
            },
            DatabaseValidationFailed invalid => invalid,
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DeleteTenantTypeAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string key,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(key);
        var tenancy = sdk.Tenancy(projectId);
        return await tenancy.GetSettingsAsync(cancellationToken) switch
        {
            TenancySettings { PersonalDatabases: true } when key == PersonType.Key =>
                new DatabaseValidationFailed("Turn off personal databases before removing the Person type."),
            TenancySettings current when current.Types.All(type => type.Key != key) =>
                new DatabaseValidationFailed($"Tenant type '{key}' no longer exists."),
            TenancySettings current => await SaveSettingsAsync(
                tenancy,
                selectedDatabase,
                current with { Types = [.. current.Types.Where(type => type.Key != key)] },
                "Tenant type removed",
                $"{current.Types.First(type => type.Key == key).Label} was removed. Its tenants and their databases stay.",
                DatabasesRoutes.TenantTypeFormId,
                cancellationToken),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> EnsureTenantAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        EnsureTenantInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var missing = (input.Type.Length == 0, input.DisplayName.Trim().Length == 0, input.ExternalId.Trim().Length == 0) switch
        {
            (true, _, _) => "Choose a tenant type.",
            (false, true, _) => "Enter a name for this tenant.",
            (false, false, true) => "Enter the external ID, the ID your app already uses for this customer.",
            (false, false, false) => null,
        };
        if (missing is not null)
        {
            return new DatabaseValidationFailed(missing);
        }

        var tenancy = sdk.Tenancy(projectId);
        var request = new EnsureTenantRequest(input.Type, input.ExternalId.Trim(), input.DisplayName.Trim(), input.Attributes.Count > 0 ? input.Attributes : null);
        return await tenancy.EnsureTenantAsync(request, cancellationToken) switch
        {
            TenantInfo tenant => new DatabaseRedirected(DatabasesRoutes.TenantsUrl(projectId, tenant.Id)),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> ProvisionDefaultsAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string tenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (tenantId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a tenant first.");
        }

        var tenancy = sdk.Tenancy(projectId);
        return await tenancy.GetTenantAsync(tenantId, cancellationToken) switch
        {
            TenantInfo info => await tenancy.EnsureTenantAsync(
                new EnsureTenantRequest(info.Type, info.ExternalId, info.DisplayName, info.Attributes), cancellationToken) switch
            {
                TenantInfo tenant => new DatabaseMutated(selectedDatabase, "Defaults provisioned", $"Reserved any missing default databases for {tenant.DisplayName}."),
                ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
            },
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> CreateTenantDatabaseAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        TenantDatabaseInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim().ToLowerInvariant();
        var environment = Or(input.Environment, TenancyForms.DefaultEnvironment);
        var service = Or(input.Service, TenancyForms.DefaultService);
        if (input.TenantId.Length == 0 || !SchemaForms.IsName(name))
        {
            return new DatabaseValidationFailed("Database names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        if (!TenancyForms.IsKey(environment) || !TenancyForms.IsKey(service))
        {
            return new DatabaseValidationFailed("Environment and service start with a lowercase letter and use a-z, 0-9 or _.");
        }

        return TenancyForms.ParsePin(input.TemplateRaw) switch
        {
            TemplatePin pin => await sdk.Tenancy(projectId).EnsureTenantDatabaseAsync(
                    input.TenantId,
                    new TenantDatabaseSpec(name, environment, service, pin.Template, pin.Version, input.Regions is { Count: > 0 } regions ? regions : null, input.Consistency),
                    cancellationToken) switch
                {
                    DatabaseInfo database => new DatabaseRedirected(DatabasesRoutes.SelectUrl(projectId, database.Name, null, input.TenantId)),
                    ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
                },
            DatabaseValidationFailed invalid => invalid,
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> RetryTenantDatabaseAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a tenant database to retry.");
        }

        return await LookupAsync(sdk, projectId, database, cancellationToken) switch
        {
            DatabaseLookupFound { Info.Tenant: { State: "failed", Template: { Length: > 0 } template, Version: int version } binding } =>
                await sdk.Tenancy(projectId).ApplySchemaRolloutAsync(template, version, [database], cancellationToken) switch
                {
                    SchemaRolloutResult { Items: [{ State: "applied" or "current" }] } =>
                        new DatabaseMutated(selectedDatabase, "Setup complete", $"{binding.Name} is ready."),
                    SchemaRolloutResult { Items: [{ State: "pending" }] } =>
                        new DatabaseMutated(selectedDatabase, "Schema reserved", $"{binding.Name} will apply the schema on its first write."),
                    SchemaRolloutResult { Items: [{ Error: { Length: > 0 } error }] } => new DatabaseValidationFailed(error),
                    SchemaRolloutResult => new DatabaseValidationFailed("Setup is incomplete. Preview the schema rollout to review the remaining changes."),
                    ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
                },
            DatabaseLookupFound => new DatabaseValidationFailed("Only a failed schema setup can be retried."),
            DatabaseLookupMissing => new DatabaseValidationFailed("That database no longer exists."),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> PinAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string database,
        bool pinned,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(database);
        if (database.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a database to pin.");
        }

        var outcome = pinned
            ? await sdk.Projects.PinDatabaseAsync(projectId, database, cancellationToken)
            : await sdk.Projects.UnpinDatabaseAsync(projectId, database, cancellationToken);
        return outcome switch
        {
            DashboardPreferenceState => new DatabaseMutated(
                selectedDatabase,
                pinned ? "Pinned" : "Unpinned",
                pinned ? $"{DatabasesRoutes.ShortHandle(database)} stays at the top of your databases." : $"{DatabasesRoutes.ShortHandle(database)} was removed from your pins."),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> ClearRecentsAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        return await sdk.Projects.ClearRecentDatabasesAsync(projectId, cancellationToken) switch
        {
            DashboardPreferenceState => new DatabaseMutated(selectedDatabase, "Recents cleared", "Your recently opened databases were cleared."),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> SaveViewAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        SavedViewInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name.Trim();
        if (name.Length is 0 or > 80)
        {
            return new DatabaseValidationFailed("Name the saved filter in up to 80 characters.");
        }

        if (input.Search.Length == 0 && input.TenantId.Length == 0)
        {
            return new DatabaseValidationFailed("Search or open a tenant first, then save that filter.");
        }

        var filter = new DirectoryViewFilter(Search: input.Search.Length > 0 ? input.Search : null, TenantId: input.TenantId.Length > 0 ? input.TenantId : null);
        return await sdk.Projects.CreateDirectoryViewAsync(projectId, name, filter, cancellationToken) switch
        {
            DirectoryView saved when input.MakeDefault => await DefaultViewAsync(sdk, projectId, selectedDatabase, saved.Id, $"'{saved.Name}' is saved and opens by default for everyone in this project.", cancellationToken),
            DirectoryView saved => new DatabaseMutated(selectedDatabase, "Filter saved", $"'{saved.Name}' is shared with everyone in this project.", DatabasesRoutes.SavedViewFormId),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> DeleteViewAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string viewId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (viewId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a saved filter to delete.");
        }

        return await sdk.Projects.DeleteDirectoryViewAsync(projectId, viewId, cancellationToken) switch
        {
            DeletedResponse => new DatabaseMutated(selectedDatabase, "Saved filter deleted", "The filter was removed for everyone in this project."),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> SetDefaultViewAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string viewId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        if (viewId.Length > 0)
        {
            return await DefaultViewAsync(sdk, projectId, selectedDatabase, viewId, "This filter now opens by default for everyone in this project.", cancellationToken);
        }

        return await sdk.Projects.ClearDefaultDirectoryViewAsync(projectId, cancellationToken) switch
        {
            DirectoryViewDefault => new DatabaseMutated(selectedDatabase, "Default cleared", "Databases opens unfiltered for everyone in this project."),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };
    }

    private static async ValueTask<DatabaseCommandOutcome> DefaultViewAsync(
        TerraScaleClient sdk,
        string projectId,
        string selectedDatabase,
        string viewId,
        string message,
        CancellationToken cancellationToken) =>
        await sdk.Projects.SetDefaultDirectoryViewAsync(projectId, viewId, cancellationToken) switch
        {
            DirectoryViewDefault => new DatabaseMutated(selectedDatabase, "Default filter set", message, DatabasesRoutes.SavedViewFormId),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };

    private static async ValueTask<DatabaseCommandOutcome> UpsertTypeAsync(
        TenancyClient tenancy,
        string selectedDatabase,
        string originalKey,
        TenantTypeDefinition type,
        CancellationToken cancellationToken) =>
        await tenancy.GetSettingsAsync(cancellationToken) switch
        {
            TenancySettings current when originalKey != type.Key && current.Types.Any(existing => existing.Key == type.Key) =>
                new DatabaseValidationFailed($"A tenant type with the key '{type.Key}' already exists."),
            TenancySettings current when originalKey.Length == 0 && current.Types.Count >= TenancyState.MaxTypes =>
                new DatabaseValidationFailed($"A project holds up to {TenancyState.MaxTypes} tenant types."),
            TenancySettings { PersonalDatabases: true } when originalKey == PersonType.Key && type.Key != PersonType.Key =>
                new DatabaseValidationFailed("Turn off personal databases before renaming the Person type."),
            TenancySettings current => await SaveSettingsAsync(
                tenancy,
                selectedDatabase,
                current with { Types = Replace(current.Types, originalKey, type) },
                "Tenant type saved",
                $"New {type.Label} tenants get {Plural(type.Databases?.Count ?? 0, "database")} and keep {Plural(type.Fields?.Count ?? 0, "detail")}.",
                DatabasesRoutes.TenantTypeFormId,
                cancellationToken),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };

    private static async ValueTask<DatabaseCommandOutcome> SaveSettingsAsync(
        TenancyClient tenancy,
        string selectedDatabase,
        TenancySettings settings,
        string title,
        string message,
        string? resetFormId,
        CancellationToken cancellationToken) =>
        await tenancy.UpdateSettingsAsync(settings, cancellationToken) switch
        {
            TenancySettings => new DatabaseMutated(selectedDatabase, title, message, resetFormId),
            ApiFailure failure => new DatabaseApiFailed(selectedDatabase, failure),
        };

    private static TenancySettings OptIn(TenancySettings current, TenancyOptInInput input)
    {
        if (!input.Enabled)
        {
            return new TenancySettings(false, []);
        }

        var types = current.Types.Count > 0 ? current.Types : [PersonType, OrganizationType];
        if (input.PersonalDatabases && types.All(type => type.Key != PersonType.Key))
        {
            types = [PersonType, .. types];
        }

        return new TenancySettings(input.PersonalDatabases, types);
    }

    private static IReadOnlyList<TenantTypeDefinition> Replace(IReadOnlyList<TenantTypeDefinition> types, string originalKey, TenantTypeDefinition type)
    {
        var index = originalKey.Length == 0 ? -1 : types.ToList().FindIndex(existing => existing.Key == originalKey);
        return index < 0 ? [.. types, type] : [.. types.Take(index), type, .. types.Skip(index + 1)];
    }

    private static string Or(string value, string fallback) => value.Trim().ToLowerInvariant() is { Length: > 0 } trimmed ? trimmed : fallback;

    private static string Plural(int count, string noun) => count switch
    {
        0 => $"no {noun}s",
        1 => $"1 {noun}",
        _ => $"{count} {noun}s",
    };
}
