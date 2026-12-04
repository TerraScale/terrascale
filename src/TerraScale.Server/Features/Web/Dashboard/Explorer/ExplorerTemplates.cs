using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public sealed record ExplorerPage(
    ExplorerScope Scope,
    IReadOnlyList<DatabaseInfo> Databases,
    IReadOnlyList<CollectionDefinition> Collections,
    CollectionDefinition Collection,
    ExplorerRunOutcome Results);

public static class ExplorerTemplates
{
    private const string QueryUrl = "/app/_/explorer/query";
    private const string DocumentsUrl = "/app/_/explorer/documents";
    private const string ExplorerUrl = "/app/_/explorer";

    private static readonly string[] FilterOperators =
    [
        nameof(FilterOperator.Eq),
        nameof(FilterOperator.Neq),
        nameof(FilterOperator.Gt),
        nameof(FilterOperator.Gte),
        nameof(FilterOperator.Lt),
        nameof(FilterOperator.Lte),
        nameof(FilterOperator.Contains),
        nameof(FilterOperator.StartsWith),
        nameof(FilterOperator.EndsWith),
        nameof(FilterOperator.IsNull),
    ];

    private static readonly string[] AggregateFunctions =
    [
        nameof(AggregateFunction.Count),
        nameof(AggregateFunction.Sum),
        nameof(AggregateFunction.Avg),
        nameof(AggregateFunction.Min),
        nameof(AggregateFunction.Max),
    ];

    public static string Workspace(string bodyHtml) =>
        $"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <div>
        <div class="workspace-title">Document Explorer</div>
        <div class="card-sub">Browse, query, search, aggregate and edit documents.</div>
        </div>
        </header>
        <div class="workspace-body">
        {bodyHtml}
        </div>
        </main>
        """;

    public static string Notice(string title, string message) =>
        $"""
        <div class="card empty-state">
        <h3>{WebHtml.Enc(title)}</h3>
        <p class="muted">{WebHtml.Enc(message)}</p>
        </div>
        """;

    public static string ErrorAlert(string title, string message) =>
        $"""
        <div class="alert alert-error"><div class="stack-sm">
        <strong>{WebHtml.Enc(title)}</strong><span>{WebHtml.Enc(message)}</span>
        </div></div>
        """;

    public static string Toolbar(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        string selectedDatabase,
        IReadOnlyList<CollectionDefinition> collections,
        CollectionDefinition? selectedCollection)
    {
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(collections);
        var sb = new StringBuilder();
        sb.Append("<section class=\"card\"><div class=\"row-between\"><div class=\"row\">");

        var databaseChange = $"@get({WebHtml.JsString($"{ExplorerUrl}?projectId={WebHtml.Url(projectId)}&database=")}"
            + " + encodeURIComponent($expDb))";
        sb.Append("<label class=\"field\"><span class=\"field-label\">Database</span>");
        sb.Append("<select class=\"select\" data-bind=\"expDb\" data-on:change=\"").Append(WebHtml.Enc(databaseChange)).Append("\">");
        foreach (var database in databases)
        {
            AppendOption(sb, database.Name, database.Name == selectedDatabase);
        }

        sb.Append("</select></label>");

        if (collections.Count > 0)
        {
            var collectionChange = $"@get({WebHtml.JsString($"{ExplorerUrl}?projectId={WebHtml.Url(projectId)}&database=")}"
                + " + encodeURIComponent($expDb) + '&collection=' + encodeURIComponent($expCol))";
            sb.Append("<label class=\"field\"><span class=\"field-label\">Collection</span>");
            sb.Append("<select class=\"select\" data-bind=\"expCol\" data-on:change=\"");
            sb.Append(WebHtml.Enc(collectionChange)).Append("\">");
            foreach (var collection in collections)
            {
                AppendOption(sb, collection.Name, collection.Name == selectedCollection?.Name);
            }

            sb.Append("</select></label>");
        }

        sb.Append("</div>");
        if (selectedCollection is { } active)
        {
            sb.Append("<div class=\"row\">").Append(ModeBadge(active.Mode));
            sb.Append("<span class=\"badge badge-muted\">").Append(Plural(active.Fields.Count, "field", "fields")).Append("</span>");
            sb.Append("<span class=\"badge badge-muted\">").Append(Plural(active.Relations.Count, "relation", "relations"));
            sb.Append("</span>");
            sb.Append("<span class=\"badge badge-muted\">").Append(Plural(active.Indexes.Count, "index", "indexes")).Append("</span>");
            sb.Append("</div>");
        }

        sb.Append("</div>");
        if (selectedCollection is { } summary && (summary.Fields.Count > 0 || summary.Relations.Count > 0))
        {
            sb.Append("<div class=\"row\">");
            foreach (var field in summary.Fields)
            {
                AppendFieldChip(sb, field);
            }

            foreach (var relation in summary.Relations)
            {
                sb.Append("<span class=\"badge badge-accent\"><span class=\"mono\">").Append(WebHtml.Enc(relation.Name));
                sb.Append("</span> → ");
                sb.Append(WebHtml.Enc(relation.TargetCollection)).Append(relation.Many ? " (many)" : " (one)").Append("</span>");
            }

            sb.Append("</div>");
        }

        sb.Append("</section>");
        return sb.ToString();
    }

    public static string Page(ExplorerPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var sb = new StringBuilder();
        sb.Append(Toolbar(page.Scope.ProjectId, page.Databases, page.Scope.Database, page.Collections, page.Collection));
        sb.Append(FieldList(page.Collection, page.Results));
        sb.Append("<div class=\"grid-2\">");
        sb.Append(QueryRunner(page.Collection));
        sb.Append(Editor(page.Collection));
        sb.Append("</div>");
        sb.Append(Results(page.Scope, page.Results));
        return sb.ToString();
    }

    public static string Results(ExplorerScope scope, ExplorerRunOutcome outcome)
    {
        var inner = outcome switch
        {
            ExplorerDocumentsView documents => DocumentsResults(scope, documents),
            ExplorerAggregateView aggregate => AggregateResults(aggregate),
            ExplorerRunFailed failed => ErrorAlert("Query failed", failed.Message),
            null => ErrorAlert("Query failed", "No results were produced."),
        };
        return $"""
            <section id="explorer-results" class="card">
            {inner}
            </section>
            """;
    }

    private static string QueryRunner(CollectionDefinition collection)
    {
        var sb = new StringBuilder();
        sb.Append("<section class=\"card\">");
        sb.Append("""
            <div class="card-header"><div><div class="card-title">Query Runner</div>
            <div class="card-sub">Filter, sort, include relations, search with FTS5 BM25, or aggregate.</div></div></div>
            <div class="tabs" role="tablist">
            <button type="button" class="tab" data-class:active="$queryMode === 'query'" data-on:click="$queryMode = 'query'">Query</button>
            <button type="button" class="tab" data-class:active="$queryMode === 'search'"
             data-on:click="$queryMode = 'search'">Full-Text Search</button>
            <button type="button" class="tab" data-class:active="$queryMode === 'aggregate'"
             data-on:click="$queryMode = 'aggregate'">Aggregate</button>
            </div>
            """);

        sb.Append("<div class=\"stack\" data-show=\"$queryMode === 'query'\">");
        sb.Append("<div class=\"builder-row\">");
        sb.Append("""<label class="field"><span class="field-label">Filter field</span>""");
        sb.Append("""<input class="input mono" list="explorer-fields" data-bind="filterField" placeholder="status" /></label>""");
        sb.Append("""<label class="field"><span class="field-label">Operator</span><select class="select" data-bind="filterOp">""");
        foreach (var op in FilterOperators)
        {
            AppendOption(sb, op, op == nameof(FilterOperator.Eq));
        }

        sb.Append("</select></label>");
        sb.Append("""
            <label class="field"><span class="field-label">Value</span>
            <input class="input mono" data-bind="filterValue" data-attr:disabled="$filterOp === 'IsNull'"
             placeholder="true, 42 or text" /></label>
            <button type="button" class="btn btn-ghost btn-sm"
             data-on:click="$filterField = ''; $filterValue = ''; $filterOp = 'Eq'">Clear</button>
            </div>
            <div class="field-hint">Values like <span class="mono">true</span> or <span class="mono">42</span>
             are sent as JSON scalars; anything else is text.</div>
            """);

        sb.Append("<div class=\"field\"><span class=\"field-label\">Include relations</span>");
        sb.Append("""<input class="input mono" data-bind="includeRelations" placeholder="author, comments" />""");
        var relations = ExplorerHelper.RelationNames(collection);
        if (relations.Length > 0)
        {
            sb.Append("<div class=\"row\">");
            foreach (var relation in relations)
            {
                AppendRelationChip(sb, relation);
            }

            sb.Append("</div>");
        }
        else
        {
            sb.Append("<span class=\"field-hint\">This collection has no Ref fields or relations defined.</span>");
        }

        sb.Append("</div>");
        sb.Append("""
            <div class="form-grid-2">
            <label class="field"><span class="field-label">Sort field</span>
            <input class="input mono" list="explorer-fields" data-bind="sortField" placeholder="created_at" /></label>
            <label class="field"><span class="field-label">Direction</span>
            <select class="select" data-bind="sortDir"><option value="Asc">Asc</option><option value="Desc">Desc</option></select></label>
            <label class="field"><span class="field-label">Limit</span>
            <input class="input" type="number" min="1" max="1000" data-bind="queryLimit" /></label>
            <label class="field"><span class="field-label">Offset</span>
            <input class="input" type="number" min="0" data-bind="queryOffset" /></label>
            </div>
            <div class="row">
            <button type="button" class="btn btn-primary" data-on:click="@post('/app/_/explorer/query')">Run Query</button>
            </div>
            </div>
            """);

        sb.Append("""
            <div class="stack" data-show="$queryMode === 'search'">
            <label class="field"><span class="field-label">Search query</span>
            <input class="input" data-bind="searchQuery" placeholder="hello world"
             data-on:keydown="evt.key === 'Enter' &amp;&amp; @post('/app/_/explorer/query')" /></label>
            <div class="form-grid-2">
            <label class="field"><span class="field-label">Limit</span>
            <input class="input" type="number" min="1" max="200" data-bind="queryLimit" /></label>
            <label class="field"><span class="field-label">Offset</span>
            <input class="input" type="number" min="0" data-bind="queryOffset" /></label>
            </div>
            <div class="field-hint">Full-text search uses SQLite FTS5 with BM25 ranking over searchable fields.</div>
            <div class="row">
            <button type="button" class="btn btn-primary" data-on:click="@post('/app/_/explorer/query')">Search</button>
            </div>
            </div>
            """);

        sb.Append("<div class=\"stack\" data-show=\"$queryMode === 'aggregate'\"><div class=\"form-grid-2\">");
        sb.Append("""
            <label class="field"><span class="field-label">Group by</span>
            <input class="input mono" list="explorer-fields" data-bind="aggGroupBy" placeholder="status, owner" /></label>
            """);
        sb.Append("""<label class="field"><span class="field-label">Function</span><select class="select" data-bind="aggFn">""");
        foreach (var function in AggregateFunctions)
        {
            AppendOption(sb, function, function == nameof(AggregateFunction.Count));
        }

        sb.Append("</select></label>");
        sb.Append("""
            <label class="field"><span class="field-label">Field</span>
            <input class="input mono" list="explorer-fields" data-bind="aggField" placeholder="amount" /></label>
            <label class="field"><span class="field-label">Alias</span>
            <input class="input mono" data-bind="aggAlias" placeholder="value" /></label>
            </div>
            <div class="row">
            <button type="button" class="btn btn-primary" data-on:click="@post('/app/_/explorer/query')">Run Aggregate</button>
            </div>
            </div>
            """);
        sb.Append("</section>");
        return sb.ToString();
    }

    private static string Editor(CollectionDefinition collection)
    {
        var sb = new StringBuilder();
        sb.Append("<section id=\"explorer-editor\" class=\"card\">");
        sb.Append("<div class=\"card-header\"><div>");
        sb.Append("<div class=\"card-title\" data-text=\"$editDocId === '' ? 'Insert Document' : 'Edit Document'\">Insert Document</div>");
        sb.Append("<div class=\"card-sub\">JSON payload for <span class=\"mono\">").Append(WebHtml.Enc(collection.Name));
        sb.Append("</span>.</div>");
        sb.Append("</div>").Append(ModeBadge(collection.Mode)).Append("</div>");
        sb.Append("""
            <div class="alert alert-warn" data-show="$editDocId !== ''">
            <span>Editing document: <span class="mono" data-text="$editDocId"></span></span>
            </div>
            <textarea class="textarea" rows="14" spellcheck="false" data-bind="docJson"></textarea>
            <div class="row">
            <button type="button" class="btn btn-primary" data-show="$editDocId === ''"
             data-on:click="@post('/app/_/explorer/documents')">Insert Document</button>
            <button type="button" class="btn btn-primary" data-show="$editDocId !== ''"
             data-on:click="@patch('/app/_/explorer/documents/' + encodeURIComponent($editDocId))">Save Changes</button>
            <button type="button" class="btn btn-ghost" data-show="$editDocId !== ''"
             data-on:click="$editDocId = ''; $docJson = $docTemplate">Cancel Edit</button>
            <button type="button" class="btn btn-ghost" data-show="$editDocId === ''"
             data-on:click="$docJson = $docTemplate">Reset Template</button>
            </div>
            """);
        sb.Append("</section>");
        return sb.ToString();
    }

    private static string FieldList(CollectionDefinition collection, ExplorerRunOutcome results)
    {
        var names = new List<string>();
        foreach (var field in collection.Fields)
        {
            AddName(names, field.Name);
        }

        AddName(names, "created_at");
        AddName(names, "updated_at");
        IReadOnlyList<StoredDocument> sampled = results switch
        {
            ExplorerDocumentsView documents => documents.Response.Items,
            ExplorerAggregateView => [],
            ExplorerRunFailed => [],
            null => [],
        };
        foreach (var document in sampled)
        {
            foreach (var key in document.Data.Keys)
            {
                AddName(names, key);
            }
        }

        var sb = new StringBuilder("<datalist id=\"explorer-fields\">");
        foreach (var name in names)
        {
            sb.Append("<option value=\"").Append(WebHtml.Enc(name)).Append("\"></option>");
        }

        sb.Append("</datalist>");
        return sb.ToString();
    }

    private static string DocumentsResults(ExplorerScope scope, ExplorerDocumentsView view)
    {
        var response = view.Response;
        var sb = new StringBuilder();
        var label = view.Mode == ExplorerHelper.ModeSearch ? "Search results · BM25" : "Query results";
        var range = response.Items.Count == 0
            ? $"0 of {Number(response.Total)}"
            : $"{Number(response.Offset + 1L)}–{Number(response.Offset + (long)response.Items.Count)} of {Number(response.Total)}";

        sb.Append("<div class=\"row-between\"><div class=\"row\">");
        sb.Append("<span class=\"card-title\">").Append(label).Append("</span>");
        sb.Append("<span class=\"badge badge-accent\">").Append(WebHtml.Enc(range)).Append("</span>");
        sb.Append("<span class=\"badge badge-muted\">").Append(Elapsed(view.ElapsedMs)).Append("</span>");
        sb.Append("</div><div class=\"row\">");
        var hasPrevious = response.Offset > 0;
        var hasNext = response.Offset + (long)response.Items.Count < response.Total;
        AppendPageButton(sb, "Previous", view.Mode, Math.Max(0, response.Offset - response.Limit), hasPrevious);
        AppendPageButton(sb, "Next", view.Mode, response.Offset + response.Limit, hasNext);
        sb.Append("</div></div>");

        if (response.Items.Count == 0)
        {
            sb.Append(Notice("No documents", "Nothing matched. Adjust the query or insert a document."));
            return sb.ToString();
        }

        sb.Append("<div class=\"stack-sm\">");
        foreach (var document in response.Items)
        {
            AppendDocument(sb, scope, document, view.Included);
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static void AppendDocument(StringBuilder sb, ExplorerScope scope, StoredDocument document, IReadOnlyList<string> included)
    {
        var display = ExplorerHelper.PrettyData(document.Data, []);
        var editable = ExplorerHelper.PrettyData(document.Data, included);
        var editAction = $"$editDocId = {WebHtml.JsString(document.Id)}; $docJson = {WebHtml.JsString(editable)}; "
            + "document.getElementById('explorer-editor').scrollIntoView()";
        var deleteUrl = $"{DocumentsUrl}/{WebHtml.Url(document.Id)}?projectId={WebHtml.Url(scope.ProjectId)}"
            + $"&database={WebHtml.Url(scope.Database)}&collection={WebHtml.Url(scope.Collection)}";
        var deleteAction = $"confirm({WebHtml.JsString($"Delete document {document.Id}?")}) && @delete({WebHtml.JsString(deleteUrl)})";

        sb.Append("<article class=\"doc-card\"><div class=\"row-between\"><div class=\"stack-sm\">");
        sb.Append("<span class=\"mono\">").Append(WebHtml.Enc(document.Id)).Append("</span>");
        sb.Append("<span class=\"muted\">Created ").Append(WebHtml.FormatDate(document.CreatedAt));
        sb.Append(" · Updated ").Append(WebHtml.FormatDate(document.UpdatedAt)).Append("</span>");
        sb.Append("</div><div class=\"row\">");
        sb.Append("<button type=\"button\" class=\"btn btn-secondary btn-sm\" data-on:click=\"").Append(WebHtml.Enc(editAction));
        sb.Append("\">Edit</button>");
        sb.Append("<button type=\"button\" class=\"btn btn-danger btn-sm\" data-on:click=\"").Append(WebHtml.Enc(deleteAction));
        sb.Append("\">Delete</button>");
        sb.Append("</div></div>");
        sb.Append("<pre>").Append(WebHtml.Enc(display)).Append("</pre>");
        sb.Append("</article>");
    }

    private static string AggregateResults(ExplorerAggregateView view)
    {
        var rows = view.Response.Rows;
        var sb = new StringBuilder();
        sb.Append("<div class=\"row\">");
        sb.Append("<span class=\"card-title\">Aggregate results</span>");
        sb.Append("<span class=\"badge badge-accent\">").Append(Plural(rows.Count, "row", "rows")).Append("</span>");
        sb.Append("<span class=\"badge badge-muted\">").Append(Elapsed(view.ElapsedMs)).Append("</span>");
        sb.Append("</div>");

        if (rows.Count == 0)
        {
            sb.Append(Notice("No rows", "The aggregation produced no groups."));
            return sb.ToString();
        }

        var columns = new List<string>();
        foreach (var row in rows)
        {
            foreach (var key in row.Keys)
            {
                AddName(columns, key);
            }
        }

        sb.Append("<div class=\"table-wrap\"><table class=\"table\"><thead><tr>");
        foreach (var column in columns)
        {
            sb.Append("<th>").Append(WebHtml.Enc(column)).Append("</th>");
        }

        sb.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            sb.Append("<tr>");
            foreach (var column in columns)
            {
                var cell = row.TryGetValue(column, out var value) ? CellText(value) : string.Empty;
                sb.Append("<td class=\"mono\">").Append(WebHtml.Enc(cell)).Append("</td>");
            }

            sb.Append("</tr>");
        }

        sb.Append("</tbody></table></div>");
        return sb.ToString();
    }

    private static string CellText(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { } text
        ? text
        : value.GetRawText();

    private static void AppendPageButton(StringBuilder sb, string label, string mode, int offset, bool enabled)
    {
        var action = $"$queryMode = {WebHtml.JsString(mode)}; $queryOffset = {Number(offset)}; @post({WebHtml.JsString(QueryUrl)})";
        sb.Append("<button type=\"button\" class=\"btn btn-secondary btn-sm\"");
        if (!enabled)
        {
            sb.Append(" disabled");
        }

        sb.Append(" data-on:click=\"").Append(WebHtml.Enc(action)).Append("\">").Append(label).Append("</button>");
    }

    private static void AppendRelationChip(StringBuilder sb, string relation)
    {
        var name = WebHtml.JsString(relation);
        var action = $"$includeRelations = $includeRelations.split(',').map(s => s.trim()).includes({name})"
            + $" ? $includeRelations : ($includeRelations.trim() === '' ? {name} : $includeRelations.trim() + ', ' + {name})";
        sb.Append("<button type=\"button\" class=\"badge badge-accent\" data-on:click=\"").Append(WebHtml.Enc(action)).Append("\">+ ");
        sb.Append("<span class=\"mono\">").Append(WebHtml.Enc(relation)).Append("</span></button>");
    }

    private static void AppendFieldChip(StringBuilder sb, FieldDefinition field)
    {
        sb.Append("<span class=\"badge badge-muted\"><span class=\"mono\">").Append(WebHtml.Enc(field.Name)).Append("</span> ");
        sb.Append(TypeLabel(field.Type));
        if (field is { Type: FieldType.Ref, RefCollection: { } target })
        {
            sb.Append(" → ").Append(WebHtml.Enc(target));
        }

        if (field.Required)
        {
            sb.Append(" · required");
        }

        if (field.Unique)
        {
            sb.Append(" · unique");
        }

        if (field.Searchable)
        {
            sb.Append(" · searchable");
        }

        sb.Append("</span>");
    }

    private static void AppendOption(StringBuilder sb, string value, bool selected)
    {
        sb.Append("<option value=\"").Append(WebHtml.Enc(value)).Append('"');
        if (selected)
        {
            sb.Append(" selected");
        }

        sb.Append('>').Append(WebHtml.Enc(value)).Append("</option>");
    }

    private static void AddName(List<string> names, string name)
    {
        if (!names.Contains(name, StringComparer.Ordinal))
        {
            names.Add(name);
        }
    }

    private static string ModeBadge(CollectionMode mode) => mode switch
    {
        CollectionMode.Schemaless => "<span class=\"badge badge-muted\">Schemaless</span>",
        CollectionMode.Schema => "<span class=\"badge badge-accent\">Schema</span>",
        CollectionMode.Hybrid => "<span class=\"badge badge-warn\">Hybrid</span>",
        _ => throw new UnreachableException(),
    };

    private static string TypeLabel(FieldType type) => type switch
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

    private static string Plural(int count, string singular, string plural) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? singular : plural)}");

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Elapsed(double milliseconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{milliseconds:0.##} ms");
}
