using System.Diagnostics;
using System.Text;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard.Databases;

internal static class DatabasesTemplates
{
    private const string StageFieldExpression =
        "if ($fieldName.trim() !== '') { "
        + "$draftFields = [...$draftFields, {name: $fieldName.trim(), type: $fieldType, required: $fieldRequired, "
        + "unique: $fieldUnique, searchable: $fieldSearchable, refCollection: $fieldType === 'Ref' ? $fieldRefCollection : '', "
        + "onDelete: $fieldOnDelete, defaultValue: $fieldDefault}]; "
        + "$fieldName = ''; $fieldDefault = ''; $fieldRequired = false; $fieldUnique = false; $fieldSearchable = false }";

    private const string StageIndexExpression =
        "if ($idxName.trim() !== '' && $idxFields.trim() !== '') { "
        + "$draftIndexes = [...$draftIndexes, {name: $idxName.trim(), fields: $idxFields, unique: $idxUnique}]; "
        + "$idxName = ''; $idxFields = ''; $idxUnique = false }";

    private const string StagedFieldsPreview =
        "$draftFields.map(f => f.name + '  ' + f.type"
        + " + (f.type === 'Ref' ? '  FK -> ' + f.refCollection + ' (' + f.onDelete + ')' : '')"
        + " + (f.required ? '  required' : '') + (f.unique ? '  unique' : '') + (f.searchable ? '  searchable' : '')"
        + " + (f.defaultValue ? '  default=' + f.defaultValue : '')).join('\\n')";

    private const string StagedIndexesPreview =
        "$draftIndexes.map(i => i.name + '  (' + i.fields + ')' + (i.unique ? '  UNIQUE' : '')).join('\\n')";

    private static readonly FieldType[] FieldTypes =
    [
        FieldType.Text,
        FieldType.Whole,
        FieldType.Real,
        FieldType.Bool,
        FieldType.DateTime,
        FieldType.Json,
        FieldType.Ref,
    ];

    private static readonly OnDeleteAction[] OnDeleteActions = [OnDeleteAction.Restrict, OnDeleteAction.Cascade, OnDeleteAction.SetNull];

    private static readonly CollectionMode[] Modes = [CollectionMode.Schemaless, CollectionMode.Schema, CollectionMode.Hybrid];

    public static string Workspace(ProjectInfo project, IReadOnlyList<DatabaseInfo> databases, string selectedDatabase, string mainHtml)
    {
        var items = new StringBuilder();
        foreach (var database in databases)
        {
            items.Append(DatabaseItem(project.Id, database, string.Equals(database.Name, selectedDatabase, StringComparison.Ordinal)));
        }

        var list = databases.Count == 0 ? "<p class=\"field-hint\">No databases yet.</p>" : items.ToString();
        var create = "@post('" + DatabasesHelper.CreateDatabaseUrl(project.Id) + "')";
        return $$"""
            <main id="workspace-main" class="workspace" data-signals__ifmissing="{{A(DatabasesHelper.FormDefaults)}}">
            <header class="workspace-header">
            <div class="stack-sm">
            <h1 class="workspace-title">Databases &amp; Collections</h1>
            <span class="muted">{{E(project.Name)}} &middot; {{DatabasesHelper.Num(databases.Count)}} databases</span>
            </div>
            </header>
            <div class="workspace-body">
            <div class="split-layout">
            <aside class="split-sidebar">
            <span class="field-label">Databases</span>
            {{list}}
            <hr class="divider" />
            <div class="stack-sm">
            <label class="field"><span class="field-label">New database</span><input class="input mono" data-bind="newDbName" placeholder="analytics" autocomplete="off" spellcheck="false" data-on:keydown="{{A("evt.key === 'Enter' && " + create)}}" /></label>
            <button type="button" class="btn btn-primary btn-sm" data-on:click="{{A(create)}}">Create database</button>
            <span class="field-hint">Lowercase letters, digits and underscores; must start with a letter.</span>
            </div>
            </aside>
            <section class="split-main">
            {{mainHtml}}
            </section>
            </div>
            </div>
            </main>
            """;
    }

    public static string NoProject() => """
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <h1 class="workspace-title">Databases &amp; Collections</h1>
        </header>
        <div class="workspace-body">
        <div class="empty-state">
        <h3>Create a project first</h3>
        <p>Databases live inside a project. Create a project from the project switcher, then come back here to add databases and collections.</p>
        </div>
        </div>
        </main>
        """;

    public static string Unavailable(string message) => $$"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <h1 class="workspace-title">Databases &amp; Collections</h1>
        </header>
        <div class="workspace-body">
        {{Alert(message)}}
        </div>
        </main>
        """;

    public static string NoDatabases() => """
        <div class="empty-state">
        <h3>No databases yet</h3>
        <p>Create your first database from the panel on the left. Each database is an isolated document store with its own collections.</p>
        </div>
        """;

    public static string Alert(string message) => $"<div class=\"alert alert-error\"><span>{E(message)}</span></div>";

    public static string DatabaseMain(
        ProjectInfo project,
        DatabaseInfo database,
        IReadOnlyList<CollectionDefinition> collections,
        string selectedCollection)
    {
        var refresh = "@get('" + DatabasesHelper.PartialUrl(project.Id, database.Name, selectedCollection) + "')";
        var delete = "confirm(" + WebHtml.JsString($"Delete database '{database.Name}' and all of its collections? This cannot be undone.")
            + ") && @delete('" + DatabasesHelper.DatabaseUrl(project.Id, database.Name) + "')";
        var cards = new StringBuilder();
        foreach (var collection in collections)
        {
            cards.Append(CollectionCard(
                project.Id,
                database.Name,
                collection,
                collections,
                string.Equals(collection.Name, selectedCollection, StringComparison.Ordinal)));
        }

        var list = collections.Count == 0
            ? """
              <div class="empty-state">
              <h3>No collections yet</h3>
              <p>Use the builder above to create a Schemaless, Schema or Hybrid collection.</p>
              </div>
              """
            : cards.ToString();
        return $$"""
            <div class="card">
            <div class="card-header">
            <div class="stack-sm">
            <h2 class="card-title mono">{{E(database.Name)}}</h2>
            <p class="card-sub">{{DatabasesHelper.Num(collections.Count)}} collections &middot; created {{E(WebHtml.FormatDate(database.CreatedAt))}}</p>
            </div>
            <div class="row">
            <button type="button" class="btn btn-ghost btn-sm" data-on:click="{{A(refresh)}}">Refresh</button>
            <button type="button" class="btn btn-danger btn-sm" data-on:click="{{A(delete)}}">Delete database</button>
            </div>
            </div>
            </div>
            {{CreateCollectionCard(project.Id, database.Name, collections)}}
            <div class="row-between">
            <h2 class="card-title">Collections</h2>
            <span class="badge badge-muted">{{DatabasesHelper.Num(collections.Count)}}</span>
            </div>
            {{list}}
            """;
    }

    private static string DatabaseItem(string projectId, DatabaseInfo database, bool active)
    {
        var open = "@get('" + DatabasesHelper.PartialUrl(projectId, database.Name, string.Empty) + "')";
        var activeClass = active ? " active" : string.Empty;
        var current = active ? " aria-current=\"true\"" : string.Empty;
        return $"<button type=\"button\" class=\"list-item{activeClass}\"{current} data-on:click=\"{A(open)}\">"
            + $"<span class=\"mono truncate\">{E(database.Name)}</span><span class=\"muted\">&rsaquo;</span></button>\n";
    }

    private static string CreateCollectionCard(string projectId, string database, IReadOnlyList<CollectionDefinition> collections)
    {
        var create = "@post('" + DatabasesHelper.CollectionsUrl(projectId, database) + "')";
        return $$"""
            <div class="card stack">
            <div class="card-header">
            <div class="stack-sm">
            <h2 class="card-title">Create collection</h2>
            <p class="card-sub">Pick a mode, stage typed fields with foreign-key refs, add composite or unique indexes, then create everything in one step.</p>
            </div>
            </div>
            <div class="form-grid-2">
            <label class="field"><span class="field-label">Collection name</span><input class="input mono" data-bind="colName" placeholder="orders" autocomplete="off" spellcheck="false" /></label>
            <label class="field"><span class="field-label">Mode</span><select class="select" data-bind="colMode">{{ModeOptions()}}</select></label>
            </div>
            <p class="field-hint" data-show="$colMode === 'Schemaless'">Schemaless collections store free-form JSON documents. Switch to Schema or Hybrid to declare typed columns and foreign keys.</p>
            <p class="field-hint" data-show="$colMode === 'Hybrid'">Hybrid collections enforce the typed columns below and keep any extra properties as JSON.</p>
            <div class="stack-sm" data-show="$colMode !== 'Schemaless'">
            <div class="row-between"><span class="field-label">Typed fields</span><span class="badge badge-muted" data-text="$draftFields.length + ' staged'">0 staged</span></div>
            <div class="form-grid-3">
            <label class="field"><span class="field-label">Field name</span><input class="input mono" data-bind="fieldName" placeholder="customer_id" autocomplete="off" spellcheck="false" /></label>
            <label class="field"><span class="field-label">Type</span><select class="select" data-bind="fieldType">{{TypeOptions()}}</select></label>
            <label class="field"><span class="field-label">Default value</span><input class="input mono" data-bind="fieldDefault" placeholder="optional" autocomplete="off" spellcheck="false" /></label>
            </div>
            <div class="form-grid-2" data-show="$fieldType === 'Ref'">
            <label class="field"><span class="field-label">References collection</span><select class="select" data-bind="fieldRefCollection">{{RefOptions(collections)}}</select></label>
            <label class="field"><span class="field-label">On delete</span><select class="select" data-bind="fieldOnDelete">{{OnDeleteOptions()}}</select></label>
            </div>
            <div class="row-between">
            <div class="row">{{Checkbox("fieldRequired", "Required")}}{{Checkbox("fieldUnique", "Unique")}}{{Checkbox("fieldSearchable", "Searchable")}}</div>
            <button type="button" class="btn btn-secondary btn-sm" data-on:click="{{A(StageFieldExpression)}}">+ Stage field</button>
            </div>
            <div class="stack-sm" data-show="$draftFields.length > 0">
            <pre class="code-block" data-text="{{A(StagedFieldsPreview)}}"></pre>
            <div class="row">
            <button type="button" class="btn btn-ghost btn-sm" data-on:click="$draftFields = $draftFields.slice(0, -1)">Undo last field</button>
            <button type="button" class="btn btn-ghost btn-sm" data-on:click="$draftFields = []">Clear fields</button>
            </div>
            </div>
            </div>
            <hr class="divider" />
            <div class="stack-sm">
            <div class="row-between"><span class="field-label">Indexes</span><span class="badge badge-muted" data-text="$draftIndexes.length + ' staged'">0 staged</span></div>
            <div class="inline-form">
            <label class="field"><span class="field-label">Index name</span><input class="input mono" data-bind="idxName" placeholder="by_customer" autocomplete="off" spellcheck="false" /></label>
            <label class="field"><span class="field-label">Fields (comma-separated for composite)</span><input class="input mono" data-bind="idxFields" placeholder="customer_id, created_at" autocomplete="off" spellcheck="false" /></label>
            {{Checkbox("idxUnique", "Unique")}}
            <button type="button" class="btn btn-secondary btn-sm" data-on:click="{{A(StageIndexExpression)}}">+ Stage index</button>
            </div>
            <div class="stack-sm" data-show="$draftIndexes.length > 0">
            <pre class="code-block" data-text="{{A(StagedIndexesPreview)}}"></pre>
            <div class="row">
            <button type="button" class="btn btn-ghost btn-sm" data-on:click="$draftIndexes = $draftIndexes.slice(0, -1)">Undo last index</button>
            <button type="button" class="btn btn-ghost btn-sm" data-on:click="$draftIndexes = []">Clear indexes</button>
            </div>
            </div>
            </div>
            <div class="row-between">
            <span class="field-hint">A filled-in field or index row that is not staged yet is included automatically.</span>
            <button type="button" class="btn btn-primary" data-on:click="{{A(create)}}">Create collection</button>
            </div>
            </div>
            """;
    }

    private static string CollectionCard(
        string projectId,
        string database,
        CollectionDefinition collection,
        IReadOnlyList<CollectionDefinition> collections,
        bool selected)
    {
        var name = collection.Name;
        var explorer = "@get('" + DatabasesHelper.ExplorerUrl(projectId, database, name) + "')";
        var inspect = "@get('" + DatabasesHelper.PartialUrl(projectId, database, name) + "')";
        var drop = "confirm(" + WebHtml.JsString($"Drop collection '{name}' and all of its documents? This cannot be undone.")
            + ") && @delete('" + DatabasesHelper.CollectionUrl(projectId, database, name) + "')";
        var editButton = selected
            ? "<span class=\"badge badge-accent\">Editing</span>"
            : $"<button type=\"button\" class=\"btn btn-ghost btn-sm\" data-on:click=\"{A(inspect)}\">Edit schema</button>";
        var highlight = selected ? " style=\"border-color: var(--accent);\"" : string.Empty;
        var addField = selected && collection.Mode != CollectionMode.Schemaless
            ? AddFieldForm(projectId, database, name, collections)
            : string.Empty;
        var addIndex = selected ? AddIndexForm(projectId, database, collection) : string.Empty;
        return $$"""
            <article class="card stack"{{highlight}}>
            <div class="card-header">
            <div class="stack-sm">
            <div class="row"><h3 class="card-title mono">{{E(name)}}</h3>{{ModeBadge(collection.Mode)}}</div>
            <p class="card-sub">{{DatabasesHelper.Num(collection.Fields.Count)}} fields &middot; {{DatabasesHelper.Num(collection.Indexes.Count)}} indexes</p>
            </div>
            <div class="row">
            {{editButton}}
            <button type="button" class="btn btn-secondary btn-sm" data-on:click="{{A(explorer)}}">Open in Explorer</button>
            <button type="button" class="btn btn-danger btn-sm" data-on:click="{{A(drop)}}">Drop</button>
            </div>
            </div>
            {{FieldsTable(collection)}}
            {{addField}}
            {{IndexesTable(projectId, database, collection)}}
            {{addIndex}}
            </article>
            """;
    }

    private static string FieldsTable(CollectionDefinition collection)
    {
        if (collection.Fields.Count == 0)
        {
            return collection.Mode == CollectionMode.Schemaless
                ? "<p class=\"field-hint\">Schemaless: documents are free-form JSON with system columns id, createdAt and updatedAt.</p>"
                : "<p class=\"field-hint\">No typed fields yet.</p>";
        }

        var rows = new StringBuilder();
        foreach (var field in collection.Fields)
        {
            var typeName = DatabasesHelper.FieldTypeName(field.Type);
            var typeBadge = field.Type == FieldType.Ref ? "badge badge-accent" : "badge badge-muted";
            rows.Append("<tr><td class=\"mono\">").Append(E(field.Name)).Append("</td>")
                .Append("<td><span class=\"").Append(typeBadge).Append("\">").Append(E(typeName)).Append("</span></td>")
                .Append("<td><div class=\"row\">").Append(Constraints(field)).Append("</div></td></tr>\n");
        }

        return $$"""
            <div class="table-wrap">
            <table class="table">
            <thead><tr><th>Column</th><th>Type</th><th>Constraints</th></tr></thead>
            <tbody>
            {{rows}}</tbody>
            </table>
            </div>
            """;
    }

    private static string Constraints(FieldDefinition field)
    {
        var badges = new StringBuilder();
        if (field.Type == FieldType.Ref && field.RefCollection is { } target)
        {
            badges.Append("<span class=\"badge badge-accent mono\">FK &rarr; ").Append(E(target))
                .Append(" (").Append(E(DatabasesHelper.OnDeleteName(field.OnDelete))).Append(")</span>");
        }

        if (field.Required)
        {
            badges.Append("<span class=\"badge badge-warn\">Required</span>");
        }

        if (field.Unique)
        {
            badges.Append("<span class=\"badge badge-ok\">Unique</span>");
        }

        if (field.Searchable)
        {
            badges.Append("<span class=\"badge badge-muted\">Searchable</span>");
        }

        if (field.DefaultValue is { } defaultValue)
        {
            badges.Append("<span class=\"badge badge-muted mono\">Default = ").Append(E(defaultValue)).Append("</span>");
        }

        return badges.Length == 0 ? "<span class=\"muted\">&mdash;</span>" : badges.ToString();
    }

    private static string IndexesTable(string projectId, string database, CollectionDefinition collection)
    {
        if (collection.Indexes.Count == 0)
        {
            return "<div class=\"stack-sm\"><span class=\"field-label\">Indexes</span><p class=\"field-hint\">No indexes yet.</p></div>";
        }

        var rows = new StringBuilder();
        foreach (var index in collection.Indexes)
        {
            var drop = "confirm(" + WebHtml.JsString($"Drop index '{index.Name}'?") + ") && @delete('"
                + DatabasesHelper.IndexUrl(projectId, database, collection.Name, index.Name) + "')";
            var unique = index.Unique ? "<span class=\"badge badge-ok\">UNIQUE</span>" : "<span class=\"muted\">&mdash;</span>";
            rows.Append("<tr><td class=\"mono\">").Append(E(index.Name)).Append("</td>")
                .Append("<td class=\"mono\">(").Append(E(string.Join(", ", index.Fields))).Append(")</td>")
                .Append("<td>").Append(unique).Append("</td>")
                .Append("<td><button type=\"button\" class=\"btn btn-ghost btn-sm\" data-on:click=\"").Append(A(drop))
                .Append("\">Drop</button></td></tr>\n");
        }

        return $$"""
            <div class="stack-sm">
            <span class="field-label">Indexes</span>
            <div class="table-wrap">
            <table class="table">
            <thead><tr><th>Name</th><th>Fields</th><th>Unique</th><th></th></tr></thead>
            <tbody>
            {{rows}}</tbody>
            </table>
            </div>
            </div>
            """;
    }

    private static string AddFieldForm(string projectId, string database, string collection, IReadOnlyList<CollectionDefinition> collections)
    {
        var post = "@post('" + DatabasesHelper.FieldsUrl(projectId, database, collection) + "')";
        return $$"""
            <div class="stack-sm">
            <span class="field-label">Add typed field to {{E(collection)}}</span>
            <div class="form-grid-3">
            <label class="field"><span class="field-label">Field name</span><input class="input mono" data-bind="afName" placeholder="status" autocomplete="off" spellcheck="false" /></label>
            <label class="field"><span class="field-label">Type</span><select class="select" data-bind="afType">{{TypeOptions()}}</select></label>
            <label class="field"><span class="field-label">Default value</span><input class="input mono" data-bind="afDefault" placeholder="required fields need one" autocomplete="off" spellcheck="false" /></label>
            </div>
            <div class="form-grid-2" data-show="$afType === 'Ref'">
            <label class="field"><span class="field-label">References collection</span><select class="select" data-bind="afRefCollection">{{RefOptions(collections)}}</select></label>
            <label class="field"><span class="field-label">On delete</span><select class="select" data-bind="afOnDelete">{{OnDeleteOptions()}}</select></label>
            </div>
            <div class="row-between">
            <div class="row">{{Checkbox("afRequired", "Required")}}{{Checkbox("afUnique", "Unique")}}{{Checkbox("afSearchable", "Searchable")}}</div>
            <button type="button" class="btn btn-primary btn-sm" data-on:click="{{A(post)}}">Add field</button>
            </div>
            </div>
            """;
    }

    private static string AddIndexForm(string projectId, string database, CollectionDefinition collection)
    {
        var post = "@post('" + DatabasesHelper.IndexesUrl(projectId, database, collection.Name) + "')";
        var names = new List<string>(collection.Fields.Count + 1) { "id" };
        foreach (var field in collection.Fields)
        {
            names.Add(field.Name);
        }

        var hint = collection.Mode == CollectionMode.Schema
            ? "Available columns: " + string.Join(", ", names)
            : "Columns or JSON paths (for example address.city). Typed columns: " + string.Join(", ", names);
        return $$"""
            <div class="stack-sm">
            <span class="field-label">Add composite or unique index</span>
            <div class="inline-form">
            <label class="field"><span class="field-label">Index name</span><input class="input mono" data-bind="aiName" placeholder="by_status" autocomplete="off" spellcheck="false" /></label>
            <label class="field"><span class="field-label">Fields</span><input class="input mono" data-bind="aiFields" placeholder="status, created_at" autocomplete="off" spellcheck="false" /></label>
            {{Checkbox("aiUnique", "Unique")}}
            <button type="button" class="btn btn-primary btn-sm" data-on:click="{{A(post)}}">Create index</button>
            </div>
            <span class="field-hint">{{E(hint)}}</span>
            </div>
            """;
    }

    private static string ModeBadge(CollectionMode mode)
    {
        var css = mode switch
        {
            CollectionMode.Schemaless => "badge badge-muted",
            CollectionMode.Schema => "badge badge-ok",
            CollectionMode.Hybrid => "badge badge-accent",
            _ => throw new UnreachableException(),
        };
        return $"<span class=\"{css}\">{E(DatabasesHelper.ModeName(mode))}</span>";
    }

    private static string ModeOptions()
    {
        var options = new StringBuilder();
        foreach (var mode in Modes)
        {
            var label = mode switch
            {
                CollectionMode.Schemaless => "Schemaless (free-form JSON)",
                CollectionMode.Schema => "Schema (strict typed columns)",
                CollectionMode.Hybrid => "Hybrid (typed columns + extra JSON)",
                _ => throw new UnreachableException(),
            };
            options.Append(Option(DatabasesHelper.ModeName(mode), label));
        }

        return options.ToString();
    }

    private static string TypeOptions()
    {
        var options = new StringBuilder();
        foreach (var type in FieldTypes)
        {
            var value = DatabasesHelper.FieldTypeName(type);
            var label = type switch
            {
                FieldType.Text => "Text",
                FieldType.Whole => "Whole (integer)",
                FieldType.Real => "Real (float)",
                FieldType.Bool => "Bool",
                FieldType.DateTime => "DateTime",
                FieldType.Json => "Json",
                FieldType.Ref => "Ref (foreign key)",
                _ => throw new UnreachableException(),
            };
            options.Append(Option(value, label));
        }

        return options.ToString();
    }

    private static string OnDeleteOptions()
    {
        var options = new StringBuilder();
        foreach (var action in OnDeleteActions)
        {
            var value = DatabasesHelper.OnDeleteName(action);
            options.Append(Option(value, "On delete: " + value));
        }

        return options.ToString();
    }

    private static string RefOptions(IReadOnlyList<CollectionDefinition> collections)
    {
        var options = new StringBuilder(Option(string.Empty, collections.Count == 0 ? "No collections yet" : "Select collection"));
        foreach (var collection in collections)
        {
            options.Append(Option(collection.Name, collection.Name));
        }

        return options.ToString();
    }

    private static string Option(string value, string label) => $"<option value=\"{E(value)}\">{E(label)}</option>";

    private static string Checkbox(string signal, string label) =>
        $"<label class=\"checkbox-row\"><input type=\"checkbox\" data-bind=\"{E(signal)}\" /><span>{E(label)}</span></label>";

    private static string E(string value) => WebHtml.Enc(value);

    private static string A(string expression) => WebHtml.Enc(expression);
}
