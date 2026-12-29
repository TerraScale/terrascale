using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public static class PlatformGuards
{
    private const string ProjectsCollection = "projects";
    private const string DatabasesCollection = "databases";
    private const string UsersCollection = "users";
    private const string AuthLedgerCollection = "auth_ledger";
    private const string ApiKeyLedgerCollection = "api_key_ledger";
    private const string AuthFailuresCollection = AuthFailures.Collection;

    private static bool IsPlatformStore(AuthorizedDatabase db) =>
        PlatformIdentity.IsSystemDatabase(db.Project.Id, db.Database.Name)
        || (PlatformStorage.IsSplit && PlatformIdentity.IsAuthDatabase(db.Project.Id, db.Database.Name));

    private static bool IsProtectedStore(AuthorizedDatabase db) =>
        PlatformIdentity.IsProtectedDatabase(db.Project.Id, db.Database.Name);

    public static IResult? CheckLedgerWrite(AuthorizedDatabase db, string collection)
    {
        if (!IsProtectedStore(db)
            || !(string.Equals(collection, AuthLedgerCollection, StringComparison.Ordinal)
                || string.Equals(collection, PlatformStorage.LayoutCollection, StringComparison.Ordinal)
                || collection is SystemStore.TenantsCol or SystemStore.TenancySettingsCol or SystemStore.UsedTenantIdsCol
                    or Tenancy.PersonalTenantJobs.JobsCollection or Tenancy.PersonalTenantJobs.ProgressCollection
                    or SchemaVersions.SchemaTemplateStore.TemplatesCollection or SchemaVersions.SchemaTemplateStore.RolloutsCollection
                    or DashboardPreferences.DashboardPreferencesSchema.ViewsCollection or DashboardPreferences.DashboardPreferencesSchema.DefaultsCollection
                || string.Equals(collection, ApiKeyLedgerCollection, StringComparison.Ordinal)
                || string.Equals(collection, SystemStore.ProjectFilePurgesCol, StringComparison.Ordinal)
                || string.Equals(collection, Auth.FeatureGateStore.Collection, StringComparison.Ordinal)
                || string.Equals(collection, Auth.AuthPageStore.Collection, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Apps, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Users, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                || collection is HostingSchema.AuthClients or HostingSchema.AuthGrants or HostingSchema.AuthKeys or HostingSchema.AuthLogouts
                    or HostingSchema.AppSecrets or HostingSchema.AppJobs or HostingSchema.AppTicks
                    or TerraScale.Ui.Runtime.HostingCollections.AppDescriptions
                    or TerraScale.Ui.Runtime.HostingCollections.AppAlertRules
                    or TerraScale.Ui.Runtime.HostingCollections.AppAlertStates
                    or TerraScale.Ui.Runtime.HostingCollections.AppSymbols
                    or TerraScale.Ui.Runtime.HostingCollections.AppErrorIssues
                    or TerraScale.Ui.Runtime.HostingCollections.AppErrorAlertRules
                    or TerraScale.Ui.Runtime.HostingCollections.AppErrorAlertStates
                    or TerraScale.Ui.Runtime.HostingCollections.AssetBundles
                || collection is Hosting.AppDomainStore.Routes or Hosting.AppDomainStore.Claims
                || string.Equals(collection, AuthFailuresCollection, StringComparison.Ordinal)))
        {
            return null;
        }

        return RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            "system_ledger_read_only",
            $"Documents in '{collection}' are written only by the server; they can be read but not written or deleted.");
    }

    public static IResult? CheckCoreSchemaMutation(AuthorizedDatabase db, string collection)
    {
        if (!IsProtectedStore(db) || !PlatformIdentity.IsCoreSystemCollection(collection))
        {
            return null;
        }

        return RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            "system_collection_protected",
            $"Core system collection '{collection}' schema cannot be modified.");
    }

    public static IResult? CheckDocumentDelete(AuthorizedDatabase db, string collection, string id)
    {
        if (CheckLedgerWrite(db, collection) is { } ledger)
        {
            return ledger;
        }

        if (!IsPlatformStore(db))
        {
            return null;
        }

        var protectedRecord = (string.Equals(collection, ProjectsCollection, StringComparison.Ordinal)
                && string.Equals(id, PlatformIdentity.ProjectId, StringComparison.Ordinal))
            || (string.Equals(collection, DatabasesCollection, StringComparison.Ordinal)
                && PlatformIdentity.IsProtectedDatabaseId(id))
            || (string.Equals(collection, UsersCollection, StringComparison.Ordinal)
                && string.Equals(id, db.Project.OwnerId, StringComparison.Ordinal));
        if (!protectedRecord)
        {
            return null;
        }

        return RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            "platform_record_protected",
            $"Bootstrap record '{collection}/{id}' cannot be deleted.");
    }

    public static IResult? CheckDocumentUpdate(AuthorizedDatabase db, string collection, string id, JsonElement payload, bool partial)
    {
        if (CheckLedgerWrite(db, collection) is { } ledger)
        {
            return ledger;
        }

        if (!IsPlatformStore(db))
        {
            return null;
        }

        if (string.Equals(collection, UsersCollection, StringComparison.Ordinal)
            && string.Equals(id, db.Project.OwnerId, StringComparison.Ordinal)
            && (!partial || ChangesOwnerIdentity(payload)))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                "platform_record_protected",
                "The configured platform owner's email and verification status cannot be modified.");
        }

        if (string.Equals(collection, ProjectsCollection, StringComparison.Ordinal)
            && string.Equals(id, PlatformIdentity.ProjectId, StringComparison.Ordinal))
        {
            if (IdentityFieldChanged(payload, "owner_id", db.Project.OwnerId, partial)
                || IdentityFieldChanged(payload, "name", PlatformIdentity.ProjectName, partial))
            {
                return RequestAuth.ErrorResult(
                    StatusCodes.Status409Conflict,
                    "platform_record_protected",
                    $"Bootstrap identity fields on '{collection}/{id}' cannot be modified.");
            }
        }
        else if (string.Equals(collection, DatabasesCollection, StringComparison.Ordinal)
            && ProtectedDatabaseName(id) is { } protectedName)
        {
            if (IdentityFieldChanged(payload, "project_id", PlatformIdentity.ProjectId, partial)
                || IdentityFieldChanged(payload, "name", protectedName, partial))
            {
                return RequestAuth.ErrorResult(
                    StatusCodes.Status409Conflict,
                    "platform_record_protected",
                    $"Bootstrap identity fields on '{collection}/{id}' cannot be modified.");
            }
        }

        return null;
    }

    public static IResult? CheckBulkWrite(AuthorizedDatabase db, string collection, bool isDelete, JsonElement? set = null)
    {
        if (CheckLedgerWrite(db, collection) is { } ledger)
        {
            return ledger;
        }

        if (!IsPlatformStore(db))
        {
            return null;
        }

        var isIdentityCollection = string.Equals(collection, ProjectsCollection, StringComparison.Ordinal)
            || string.Equals(collection, DatabasesCollection, StringComparison.Ordinal)
            || (string.Equals(collection, UsersCollection, StringComparison.Ordinal) && (isDelete || ChangesOwnerIdentity(set)));
        if (!isIdentityCollection)
        {
            return null;
        }

        var action = isDelete ? "delete" : "update";
        return RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            "platform_record_protected",
            $"Bulk {action} is disabled on core identity collection '{collection}' in the system database; modify individual documents instead.");
    }

    public static IResult? CheckTransaction(AuthorizedDatabase db, TransactionRequest request)
    {
        if (!IsPlatformStore(db))
        {
            return null;
        }

        if (request.Operations is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "Transaction must contain at least one operation.");
        }

        for (var i = 0; i < request.Operations.Count; i++)
        {
            var op = request.Operations[i];
            if (op is null)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"Operation {i} must declare a valid op and collection.");
            }

            IResult? blocked = CheckLedgerWrite(db, op.Collection);
            if (blocked is not null)
            {
                return blocked;
            }

            if (op.Op == TransactionOpKind.Delete && op.Id is { } deleteId)
            {
                blocked = CheckDocumentDelete(db, op.Collection, deleteId);
            }
            else if (op.Op == TransactionOpKind.Update && op.Id is { } updateId && op.Data is { } updateData)
            {
                blocked = CheckDocumentUpdate(db, op.Collection, updateId, updateData, partial: true);
            }
            else if (op.Op == TransactionOpKind.Upsert && op.Id is { } upsertId && op.Data is { } upsertData)
            {
                blocked = CheckDocumentUpdate(db, op.Collection, upsertId, upsertData, partial: false);
            }

            if (blocked is not null)
            {
                return blocked;
            }
        }

        return null;
    }

    private static string? ProtectedDatabaseName(string id) =>
        string.Equals(id, PlatformIdentity.SystemDatabaseId, StringComparison.Ordinal) ? PlatformIdentity.SystemDatabaseName
        : string.Equals(id, PlatformIdentity.AuthDatabaseId, StringComparison.Ordinal) ? PlatformIdentity.AuthDatabaseName
        : string.Equals(id, PlatformIdentity.DashboardDatabaseId, StringComparison.Ordinal) ? PlatformIdentity.DashboardDatabaseName
        : null;

    private static bool ChangesOwnerIdentity(JsonElement? set) =>
        set is { ValueKind: JsonValueKind.Object } fields
        && (fields.TryGetProperty("email", out _) || fields.TryGetProperty("email_verified", out _));

    private static bool IdentityFieldChanged(JsonElement payload, string fieldName, string expectedValue, bool partial)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return !partial;
        }

        if (!payload.TryGetProperty(fieldName, out var prop))
        {
            return !partial;
        }

        return prop.ValueKind != JsonValueKind.String
            || !string.Equals(prop.GetString(), expectedValue, StringComparison.Ordinal);
    }
}
