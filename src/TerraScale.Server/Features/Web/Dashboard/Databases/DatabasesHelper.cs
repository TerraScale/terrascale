using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

internal readonly record struct DatabasesScope(AuthenticatedUser User, ProjectInfo Project);

internal readonly record struct DatabasesNoProject(AuthenticatedUser User);

internal readonly record struct DatabasesDenied(string Message);

internal readonly union DatabasesScopeOutcome(DatabasesScope, DatabasesNoProject, UnauthorizedCaller, DatabasesDenied);

internal readonly record struct DatabasesFormError(string Message);

internal readonly union FieldDraftOutcome(FieldDefinition, DatabasesFormError);

internal readonly union FieldDraftListOutcome(IReadOnlyList<FieldDefinition>, DatabasesFormError);

internal readonly union IndexDraftOutcome(IndexDefinition, DatabasesFormError);

internal readonly union IndexDraftListOutcome(IReadOnlyList<IndexDefinition>, DatabasesFormError);

internal readonly record struct DatabasesToast(string Kind, string Message)
{
    public static DatabasesToast Ok(string message) => new("ok", message);

    public static DatabasesToast Error(string message) => new("error", message);
}

internal static class DatabasesHelper
{
    public const string BasePath = "/app/_/databases";
    public const string ExplorerPath = "/app/_/explorer";
    public const string LoginPath = "/login";

    public const string ClearNewDatabase = """
        "newDbName":""
        """;

    public const string ClearCreateCollection = """
        "colName":"","colMode":"Schemaless","draftFields":[],"draftIndexes":[],"fieldName":"","fieldType":"Text","fieldRequired":false,"fieldUnique":false,"fieldSearchable":false,"fieldRefCollection":"","fieldOnDelete":"Restrict","fieldDefault":"","idxName":"","idxFields":"","idxUnique":false
        """;

    public const string ClearAddField = """
        "afName":"","afType":"Text","afRequired":false,"afUnique":false,"afSearchable":false,"afRefCollection":"","afOnDelete":"Restrict","afDefault":""
        """;

    public const string ClearAddIndex = """
        "aiName":"","aiFields":"","aiUnique":false
        """;

    public const string FormDefaults =
        "{" + ClearNewDatabase + "," + ClearCreateCollection + "," + ClearAddField + "," + ClearAddIndex + "}";

    public static async ValueTask<IResult> RunAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        Func<DatabasesScope, JsonElement, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        var payload = await WebSignals.ReadDocumentAsync(context, cancellationToken);
        return payload switch
        {
            JsonDocument document => await RunWithDocumentAsync(auth, systemStore, context, document, action, cancellationToken),
            InvalidSignalPayload invalid => Toast(DatabasesToast.Error(invalid.Message)),
        };
    }

    public static ValueTask<IResult> RunDatabaseAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        Func<DatabasesScope, DatabaseInfo, JsonElement, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        var databaseName = WebSession.RouteValue(context, "database");
        return RunAsync(
            auth,
            systemStore,
            context,
            async (scope, signals) =>
            {
                var lookup = await systemStore.GetDatabaseByNameAsync(scope.Project.Id, databaseName, cancellationToken);
                return lookup switch
                {
                    DatabaseInfo database => await action(scope, database, signals),
                    SystemNotFound notFound => Toast(DatabasesToast.Error(notFound.Message)),
                    SystemStorageError error => Toast(DatabasesToast.Error(error.Message)),
                };
            },
            cancellationToken);
    }

    public static async ValueTask<IResult> RenderAsync(
        SystemStore systemStore,
        DocumentEngine engine,
        ProjectInfo project,
        string database,
        string collection,
        string signalExtras,
        DatabasesToast? toast,
        CancellationToken cancellationToken)
    {
        var html = await BuildWorkspaceAsync(systemStore, engine, project, database, collection, cancellationToken);
        return Patch(html, ShellSignals(project.Id, signalExtras), toast);
    }

    public static IResult Patch(string html, string signalsJson, DatabasesToast? toast) =>
        DatastarSse.Stream(async (sse, cancellationToken) =>
        {
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: cancellationToken);
            await DatastarSse.PatchSignalsAsync(sse, signalsJson, cancellationToken: cancellationToken);
            if (toast is { } message)
            {
                await DatastarSse.PatchToastAsync(sse, message.Kind, message.Message, cancellationToken);
            }
        });

    public static IResult Toast(DatabasesToast toast) =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.PatchToastAsync(sse, toast.Kind, toast.Message, cancellationToken));

    public static IResult Fail(string message) => Toast(DatabasesToast.Error(message));

    public static IResult Redirect() =>
        DatastarSse.Stream((sse, cancellationToken) => DatastarSse.RedirectAsync(sse, LoginPath, cancellationToken));

    public static string ShellSignals(string projectId, string extras)
    {
        var builder = new StringBuilder("{\"activeTab\":\"databases\",\"activeProjectId\":");
        builder.Append(WebHtml.JsString(projectId));
        if (extras.Length > 0)
        {
            builder.Append(',').Append(extras);
        }

        return builder.Append('}').ToString();
    }

    public static string Join(params ReadOnlySpan<string> fragments) => string.Join(",", fragments);

    public static string PartialUrl(string projectId, string database, string collection)
    {
        var url = BasePath + "?projectId=" + WebHtml.Url(projectId);
        if (database.Length > 0)
        {
            url += "&database=" + WebHtml.Url(database);
        }

        if (collection.Length > 0)
        {
            url += "&collection=" + WebHtml.Url(collection);
        }

        return url;
    }

    public static string ExplorerUrl(string projectId, string database, string collection) =>
        ExplorerPath + "?projectId=" + WebHtml.Url(projectId) + "&database=" + WebHtml.Url(database) + "&collection=" + WebHtml.Url(collection);

    public static string CreateDatabaseUrl(string projectId) => BasePath + "?projectId=" + WebHtml.Url(projectId);

    public static string DatabaseUrl(string projectId, string database) =>
        BasePath + "/" + WebHtml.Url(database) + "?projectId=" + WebHtml.Url(projectId);

    public static string CollectionsUrl(string projectId, string database) =>
        BasePath + "/" + WebHtml.Url(database) + "/collections?projectId=" + WebHtml.Url(projectId);

    public static string CollectionUrl(string projectId, string database, string collection) =>
        BasePath + "/" + WebHtml.Url(database) + "/collections/" + WebHtml.Url(collection) + "?projectId=" + WebHtml.Url(projectId);

    public static string FieldsUrl(string projectId, string database, string collection) =>
        BasePath + "/" + WebHtml.Url(database) + "/collections/" + WebHtml.Url(collection) + "/fields?projectId=" + WebHtml.Url(projectId);

    public static string IndexesUrl(string projectId, string database, string collection) =>
        BasePath + "/" + WebHtml.Url(database) + "/collections/" + WebHtml.Url(collection) + "/indexes?projectId=" + WebHtml.Url(projectId);

    public static string IndexUrl(string projectId, string database, string collection, string index) =>
        BasePath + "/" + WebHtml.Url(database) + "/collections/" + WebHtml.Url(collection) + "/indexes/" + WebHtml.Url(index)
            + "?projectId=" + WebHtml.Url(projectId);

    public static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string FieldTypeName(FieldType type) => type switch
    {
        FieldType.Text => "Text",
        FieldType.Whole => "Whole",
        FieldType.Real => "Real",
        FieldType.Bool => "Bool",
        FieldType.DateTime => "DateTime",
        FieldType.Json => "Json",
        FieldType.Ref => "Ref",
        _ => throw new UnreachableException(),
    };

    public static string ModeName(CollectionMode mode) => mode switch
    {
        CollectionMode.Schemaless => "Schemaless",
        CollectionMode.Schema => "Schema",
        CollectionMode.Hybrid => "Hybrid",
        _ => throw new UnreachableException(),
    };

    public static string OnDeleteName(OnDeleteAction action) => action switch
    {
        OnDeleteAction.Restrict => "Restrict",
        OnDeleteAction.Cascade => "Cascade",
        OnDeleteAction.SetNull => "SetNull",
        _ => throw new UnreachableException(),
    };

    public static CollectionMode? ParseMode(string text) => text switch
    {
        "Schemaless" => CollectionMode.Schemaless,
        "Schema" => CollectionMode.Schema,
        "Hybrid" => CollectionMode.Hybrid,
        _ => null,
    };

    public static FieldDraftOutcome ParseField(
        string name,
        string typeText,
        bool required,
        bool unique,
        bool searchable,
        string refCollection,
        string onDeleteText,
        string defaultValue)
    {
        if (name.Length == 0)
        {
            return new DatabasesFormError("Field name is required.");
        }

        if (ParseFieldType(typeText) is not { } type)
        {
            return new DatabasesFormError($"Field '{name}' has unknown type '{typeText}'.");
        }

        if (type != FieldType.Ref)
        {
            return new FieldDefinition(name, type, required, unique, null, OnDeleteAction.Restrict, NullIfEmpty(defaultValue), searchable);
        }

        if (ParseOnDelete(onDeleteText) is not { } onDelete)
        {
            return new DatabasesFormError($"Field '{name}' has unknown on-delete action '{onDeleteText}'.");
        }

        if (refCollection.Length == 0)
        {
            return new DatabasesFormError($"Ref field '{name}' must reference a collection.");
        }

        return new FieldDefinition(name, type, required, unique, refCollection, onDelete, NullIfEmpty(defaultValue), searchable);
    }

    public static FieldDraftListOutcome ParseFieldDrafts(JsonElement signals)
    {
        FieldDraftListOutcome outcome = Empty<FieldDefinition>();
        if (TryGetArray(signals, "draftFields", out var drafts))
        {
            foreach (var item in drafts.EnumerateArray())
            {
                outcome = AppendField(
                    outcome,
                    ParseField(
                        WebSignals.GetString(item, "name"),
                        WebSignals.GetString(item, "type"),
                        WebSignals.GetBool(item, "required"),
                        WebSignals.GetBool(item, "unique"),
                        WebSignals.GetBool(item, "searchable"),
                        WebSignals.GetString(item, "refCollection"),
                        WebSignals.GetString(item, "onDelete"),
                        WebSignals.GetRawString(item, "defaultValue")));
            }
        }

        var pendingName = WebSignals.GetString(signals, "fieldName");
        if (pendingName.Length == 0)
        {
            return outcome;
        }

        return AppendField(
            outcome,
            ParseField(
                pendingName,
                WebSignals.GetString(signals, "fieldType"),
                WebSignals.GetBool(signals, "fieldRequired"),
                WebSignals.GetBool(signals, "fieldUnique"),
                WebSignals.GetBool(signals, "fieldSearchable"),
                WebSignals.GetString(signals, "fieldRefCollection"),
                WebSignals.GetString(signals, "fieldOnDelete"),
                WebSignals.GetRawString(signals, "fieldDefault")));
    }

    public static IndexDraftOutcome ParseIndex(string name, string fieldsText, bool unique)
    {
        if (name.Length == 0)
        {
            return new DatabasesFormError("Index name is required.");
        }

        var fields = fieldsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length == 0)
        {
            return new DatabasesFormError($"Index '{name}' needs at least one field.");
        }

        return new IndexDefinition(name, fields, unique);
    }

    public static IndexDraftListOutcome ParseIndexDrafts(JsonElement signals)
    {
        IndexDraftListOutcome outcome = Empty<IndexDefinition>();
        if (TryGetArray(signals, "draftIndexes", out var drafts))
        {
            foreach (var item in drafts.EnumerateArray())
            {
                outcome = AppendIndex(
                    outcome,
                    ParseIndex(
                        WebSignals.GetString(item, "name"),
                        WebSignals.GetString(item, "fields"),
                        WebSignals.GetBool(item, "unique")));
            }
        }

        var pendingName = WebSignals.GetString(signals, "idxName");
        if (pendingName.Length == 0)
        {
            return outcome;
        }

        return AppendIndex(
            outcome,
            ParseIndex(pendingName, WebSignals.GetString(signals, "idxFields"), WebSignals.GetBool(signals, "idxUnique")));
    }

    private static FieldDraftListOutcome AppendField(FieldDraftListOutcome current, FieldDraftOutcome next) => current switch
    {
        IReadOnlyList<FieldDefinition> fields => next switch
        {
            FieldDefinition field => With(fields, field),
            DatabasesFormError error => error,
        },
        DatabasesFormError error => error,
    };

    private static IndexDraftListOutcome AppendIndex(IndexDraftListOutcome current, IndexDraftOutcome next) => current switch
    {
        IReadOnlyList<IndexDefinition> indexes => next switch
        {
            IndexDefinition index => With(indexes, index),
            DatabasesFormError error => error,
        },
        DatabasesFormError error => error,
    };

    private static IReadOnlyList<T> Empty<T>() => [];

    private static IReadOnlyList<T> With<T>(IReadOnlyList<T> items, T item) => [.. items, item];

    private static async ValueTask<IResult> RunWithDocumentAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        JsonDocument document,
        Func<DatabasesScope, JsonElement, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        using (document)
        {
            var signals = document.RootElement;
            var scope = await ResolveScopeAsync(auth, systemStore, context, signals, cancellationToken);
            return scope switch
            {
                DatabasesScope ok => await action(ok, signals),
                DatabasesNoProject => Patch(DatabasesTemplates.NoProject(), ShellSignals(string.Empty, string.Empty), null),
                UnauthorizedCaller => Redirect(),
                DatabasesDenied denied => Patch(
                    DatabasesTemplates.Unavailable(denied.Message),
                    ShellSignals(string.Empty, string.Empty),
                    DatabasesToast.Error(denied.Message)),
            };
        }
    }

    private static async ValueTask<DatabasesScopeOutcome> ResolveScopeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        JsonElement signals,
        CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, context, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await ResolveProjectAsync(auth, systemStore, context, signals, user, cancellationToken),
            UnauthorizedCaller unauthorized => unauthorized,
        };
    }

    private static async ValueTask<DatabasesScopeOutcome> ResolveProjectAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        JsonElement signals,
        AuthenticatedUser user,
        CancellationToken cancellationToken)
    {
        var projectId = WebSession.QueryValue(context, "projectId");
        if (projectId.Length == 0)
        {
            projectId = WebSignals.GetString(signals, "activeProjectId");
        }

        if (projectId.Length == 0)
        {
            var projects = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
            return projects switch
            {
                IReadOnlyList<ProjectInfo> list when list.Count > 0 => new DatabasesScope(user, list[0]),
                IReadOnlyList<ProjectInfo> => new DatabasesNoProject(user),
                SystemStorageError error => new DatabasesDenied(error.Message),
            };
        }

        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess ok => new DatabasesScope(user, ok.Project),
            AccessDenied denied when denied.StatusCode == StatusCodes.Status401Unauthorized => new UnauthorizedCaller(denied.Error.Message),
            AccessDenied denied => new DatabasesDenied(denied.Error.Message),
        };
    }

    private static async ValueTask<string> BuildWorkspaceAsync(
        SystemStore systemStore,
        DocumentEngine engine,
        ProjectInfo project,
        string database,
        string collection,
        CancellationToken cancellationToken)
    {
        var databases = await systemStore.ListDatabasesAsync(project.Id, cancellationToken);
        return databases switch
        {
            IReadOnlyList<DatabaseInfo> list => await BuildDatabaseViewAsync(engine, project, list, database, collection, cancellationToken),
            SystemStorageError error => DatabasesTemplates.Workspace(project, [], string.Empty, DatabasesTemplates.Alert(error.Message)),
        };
    }

    private static async ValueTask<string> BuildDatabaseViewAsync(
        DocumentEngine engine,
        ProjectInfo project,
        IReadOnlyList<DatabaseInfo> databases,
        string requestedDatabase,
        string requestedCollection,
        CancellationToken cancellationToken)
    {
        if (PickDatabase(databases, requestedDatabase) is not { } selected)
        {
            return DatabasesTemplates.Workspace(project, databases, string.Empty, DatabasesTemplates.NoDatabases());
        }

        var collections = await engine.ListCollectionsAsync(SystemStore.ProjectDbKey(project.Id, selected.Name), cancellationToken);
        var main = collections switch
        {
            IReadOnlyList<CollectionDefinition> definitions => DatabasesTemplates.DatabaseMain(
                project,
                selected,
                definitions,
                PickCollection(definitions, requestedCollection)),
            StorageFailure failure => DatabasesTemplates.Alert(failure.Detail),
        };
        return DatabasesTemplates.Workspace(project, databases, selected.Name, main);
    }

    private static DatabaseInfo? PickDatabase(IReadOnlyList<DatabaseInfo> databases, string requested)
    {
        foreach (var database in databases)
        {
            if (string.Equals(database.Name, requested, StringComparison.Ordinal))
            {
                return database;
            }
        }

        return databases.Count > 0 ? databases[0] : null;
    }

    private static string PickCollection(IReadOnlyList<CollectionDefinition> collections, string requested)
    {
        foreach (var collection in collections)
        {
            if (string.Equals(collection.Name, requested, StringComparison.Ordinal))
            {
                return collection.Name;
            }
        }

        return collections.Count > 0 ? collections[0].Name : string.Empty;
    }

    private static FieldType? ParseFieldType(string text) => text switch
    {
        "Text" => FieldType.Text,
        "Whole" => FieldType.Whole,
        "Real" => FieldType.Real,
        "Bool" => FieldType.Bool,
        "DateTime" => FieldType.DateTime,
        "Json" => FieldType.Json,
        "Ref" => FieldType.Ref,
        _ => null,
    };

    private static OnDeleteAction? ParseOnDelete(string text) => text switch
    {
        "Restrict" => OnDeleteAction.Restrict,
        "Cascade" => OnDeleteAction.Cascade,
        "SetNull" => OnDeleteAction.SetNull,
        _ => null,
    };

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static bool TryGetArray(JsonElement root, string name, out JsonElement array)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out array)
            && array.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        array = default;
        return false;
    }
}
