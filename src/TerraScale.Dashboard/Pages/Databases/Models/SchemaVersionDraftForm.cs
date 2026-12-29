using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaDraftEdit(SchemaTemplateRequest Template, int Active, string? Notice);

public static class SchemaDraftForm
{
    public const string FormId = "schema-versions-draft";
    public const string Op = "op";
    public const string Draft = "draft";
    public const string ActiveField = "active";
    public const string Revision = "rev";
    public const string Source = "source";
    public const string TemplateName = "dname";
    public const string TemplateVersion = "dver";
    public const string CollectionName = "cname";
    public const string ModeField = "cmode";
    public const string Visual = "visual";
    public const string FieldCount = "fn";
    public const string IndexCount = "xn";
    public const string RelationCount = "rn";
    public const string JsonText = "djson";
    public const string Preset = "preset";
    public const string FromDatabase = "fromdb";
    public const string Refresh = "refresh";
    public const string AddCollection = "add-collection";
    public const string RemoveCollection = "remove-collection";
    public const string AddField = "add-field";
    public const string AddIndex = "add-index";
    public const string AddRelation = "add-relation";
    public const string SelectPrefix = "select-";
    public const string RemoveFieldPrefix = "remove-field-";
    public const string MoveFieldPrefix = "up-field-";
    public const string RemoveIndexPrefix = "remove-index-";
    public const string RemoveRelationPrefix = "remove-relation-";
    public const string ApplyJson = "json";
    public const string LoadPreset = "preset";
    public const string Generate = "generate";
    public const string Blank = "blank";
    public const string Publish = "publish";

    public static string F(int field, string part) => $"f{field.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string X(int index, string part) => $"x{index.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string R(int relation, string part) => $"r{relation.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string TypeSignal(int field) => $"_svt{field.ToString(CultureInfo.InvariantCulture)}";

    public static SchemaDraftEdit Read(DashboardForm form, SchemaTemplateRequest fallback)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(fallback);
        var template = SchemaDraftRules.FromJson(form.Raw(Draft)) switch
        {
            SchemaTemplateRequest parsed => parsed,
            SchemaInputInvalid => fallback,
        };
        var active = Number(form[ActiveField]) is { } index && index >= 0 && index < template.Collections.Count ? index : 0;
        template = template with
        {
            Name = form[TemplateName] is { Length: > 0 } name ? name : template.Name,
            Version = Number(form[TemplateVersion]) ?? template.Version,
        };
        if (template.Collections.Count == 0 || form[Visual] != "1" || !SchemaDraftRules.FitsVisual(template.Collections[active]))
        {
            return new SchemaDraftEdit(template, active, null);
        }

        var collections = template.Collections.ToArray();
        collections[active] = Collection(form, collections[active].Description);
        return new SchemaDraftEdit(template with { Collections = collections }, active, null);
    }

    public static SchemaDraftEdit Apply(SchemaDraftEdit edit, string op)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(op);
        var template = edit.Template;
        var collections = template.Collections.ToList();
        var active = edit.Active;
        if (op == AddCollection)
        {
            if (collections.Count >= SchemaDraftRules.MaxCollections)
            {
                return edit with { Notice = $"A template holds at most {SchemaDraftRules.MaxCollections} collections." };
            }

            collections.Add(new CreateCollectionRequest(UniqueName("collection", collections.Select(static collection => collection.Name)), CollectionMode.Schema));
            return new SchemaDraftEdit(template with { Collections = collections }, collections.Count - 1, null);
        }

        if (op.StartsWith(SelectPrefix, StringComparison.Ordinal))
        {
            return edit with { Active = Index(op, SelectPrefix, collections.Count) ?? active };
        }

        if (collections.Count == 0 || active >= collections.Count)
        {
            return edit;
        }

        var current = collections[active];
        var fields = (current.Fields ?? []).ToList();
        var indexes = (current.Indexes ?? []).ToList();
        var relations = (current.Relations ?? []).ToList();
        if (op == RemoveCollection)
        {
            collections.RemoveAt(active);
            return new SchemaDraftEdit(template with { Collections = collections }, Math.Max(0, active - 1), $"Removed collection '{current.Name}'.");
        }

        if (op == AddField && fields.Count < SchemaDraftRules.MaxVisualFields)
        {
            fields.Add(new FieldDefinition(UniqueName("field", fields.Select(static field => field.Name)), FieldType.Text));
        }
        else if (op == AddIndex && indexes.Count < SchemaDraftRules.MaxVisualIndexes)
        {
            indexes.Add(new IndexDefinition(UniqueName($"{current.Name}_idx", indexes.Select(static index => index.Name)), fields.Count > 0 ? [fields[0].Name] : []));
        }
        else if (op == AddRelation && relations.Count < SchemaDraftRules.MaxVisualRelations)
        {
            var reference = fields.FirstOrDefault(static field => field.Type == FieldType.Ref);
            relations.Add(new RelationDefinition(
                UniqueName(reference?.RefCollection ?? "related", relations.Select(static relation => relation.Name)),
                reference?.RefCollection ?? string.Empty,
                reference?.Name ?? string.Empty));
        }
        else if (Index(op, RemoveFieldPrefix, fields.Count) is { } removeField)
        {
            fields.RemoveAt(removeField);
        }
        else if (Index(op, MoveFieldPrefix, fields.Count) is { } moveField && moveField > 0)
        {
            (fields[moveField - 1], fields[moveField]) = (fields[moveField], fields[moveField - 1]);
        }
        else if (Index(op, RemoveIndexPrefix, indexes.Count) is { } removeIndex)
        {
            indexes.RemoveAt(removeIndex);
        }
        else if (Index(op, RemoveRelationPrefix, relations.Count) is { } removeRelation)
        {
            relations.RemoveAt(removeRelation);
        }
        else
        {
            return edit;
        }

        collections[active] = current with
        {
            Fields = fields.Count > 0 ? fields : null,
            Indexes = indexes.Count > 0 ? indexes : null,
            Relations = relations.Count > 0 ? relations : null,
        };
        return new SchemaDraftEdit(template with { Collections = collections }, active, null);
    }

    private static CreateCollectionRequest Collection(DashboardForm form, string? previousDescription)
    {
        var mode = Enum.TryParse<CollectionMode>(form[ModeField], ignoreCase: false, out var parsedMode) && Enum.IsDefined(parsedMode)
            ? parsedMode
            : CollectionMode.Schema;
        var fields = new List<FieldDefinition>();
        for (var i = 0; i < Count(form, FieldCount, SchemaDraftRules.MaxVisualFields); i++)
        {
            fields.Add(Field(form, i));
        }

        var indexes = new List<IndexDefinition>();
        for (var i = 0; i < Count(form, IndexCount, SchemaDraftRules.MaxVisualIndexes); i++)
        {
            indexes.Add(new IndexDefinition(form[X(i, "n")], List(form[X(i, "f")]) ?? [], Flag(form, X(i, "u"))));
        }

        var relations = new List<RelationDefinition>();
        for (var i = 0; i < Count(form, RelationCount, SchemaDraftRules.MaxVisualRelations); i++)
        {
            relations.Add(new RelationDefinition(
                form[R(i, "n")],
                form[R(i, "t")],
                form[R(i, "l")],
                form[R(i, "tf")] is { Length: > 0 } targetField ? targetField : "id",
                Flag(form, R(i, "m"))));
        }

        return new CreateCollectionRequest(
            form[CollectionName],
            mode,
            fields.Count > 0 ? fields : null,
            indexes.Count > 0 ? indexes : null,
            relations.Count > 0 ? relations : null)
        {
            Description = form.Contains("description") && (previousDescription is not null || form["description"].Length > 0)
                ? form["description"]
                : previousDescription,
        };
    }

    private static FieldDefinition Field(DashboardForm form, int i)
    {
        var type = Enum.TryParse<FieldType>(form[F(i, "t")], ignoreCase: false, out var parsedType) && Enum.IsDefined(parsedType) ? parsedType : FieldType.Text;
        var isRef = type == FieldType.Ref;
        var isNumber = type is FieldType.Whole or FieldType.Real;
        var isText = type == FieldType.Text;
        var onDelete = Enum.TryParse<OnDeleteAction>(form[F(i, "od")], ignoreCase: false, out var parsedDelete) && Enum.IsDefined(parsedDelete)
            ? parsedDelete
            : OnDeleteAction.Restrict;
        return new FieldDefinition(
            form[F(i, "n")],
            type,
            Flag(form, F(i, "r")),
            Flag(form, F(i, "u")),
            isRef && form[F(i, "rc")] is { Length: > 0 } target ? target : null,
            isRef ? onDelete : OnDeleteAction.Restrict,
            !isRef && form.Raw(F(i, "d")) is { Length: > 0 } fallback ? fallback : null,
            isText && Flag(form, F(i, "s")),
            isNumber ? Real(form[F(i, "lo")]) : null,
            isNumber ? Real(form[F(i, "hi")]) : null,
            isText ? Number(form[F(i, "ml")]) : null,
            isText ? Number(form[F(i, "xl")]) : null,
            isText ? List(form.Raw(F(i, "av"))) : null);
    }

    private static int Count(DashboardForm form, string key, int max) => Math.Clamp(Number(form[key]) ?? 0, 0, max);

    private static bool Flag(DashboardForm form, string key) => form[key] is "true" or "on";

    private static int? Number(string raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Real(string raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    private static string[]? List(string raw)
    {
        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        return items.Length > 0 ? items : null;
    }

    private static int? Index(string op, string prefix, int count) =>
        op.StartsWith(prefix, StringComparison.Ordinal) && Number(op[prefix.Length..]) is { } index && index >= 0 && index < count ? index : null;

    private static string UniqueName(string stem, IEnumerable<string> existing)
    {
        var taken = existing.ToHashSet(StringComparer.Ordinal);
        var root = SchemaDraftRules.IsName(stem) && stem.Length <= 58 ? stem : "item";
        if (!taken.Contains(root))
        {
            return root;
        }

        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{root}_{i.ToString(CultureInfo.InvariantCulture)}";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return root;
    }
}
