using TerraScale.Dashboard.Runtime;
using System.Globalization;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class SchemaEditForm
{
    public const string FormId = "schema-editor-form";
    public const string Op = "op";
    public const string CollectionKey = "collection";
    public const string BaseKey = "base";
    public const string BaseSchemaKey = "bs";
    public const string ConflictsKey = "cf";
    public const string FieldCount = "fn";
    public const string IndexCount = "xn";
    public const string RelationCount = "rn";
    public const string RestoreKey = "restore";
    public const string PasteKey = "paste";
    public const string ConfirmKey = "confirm";
    public const string PlanKey = "plan";
    public const string Sync = "sync";
    public const string AddField = "add-field";
    public const string AddFieldAfter = "add-field-after";
    public const string DropField = "drop-field:";
    public const string KeepField = "keep-field:";
    public const string RevertField = "revert-field:";
    public const string AddIndex = "add-index";
    public const string DropIndex = "drop-index:";
    public const string KeepIndex = "keep-index:";
    public const string AddRelation = "add-relation";
    public const string DropRelation = "drop-relation:";
    public const string KeepRelation = "keep-relation:";
    public const string KeepTheirs = "keep-theirs:";
    public const string KeepMine = "keep-mine:";
    public const string Discard = "discard";
    public const string Review = "review";
    public const string CloseReview = "close-review";
    public const string Restore = "restore";
    public const string Paste = "paste";

    public static string F(int row, string part) => $"f{row.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string X(int row, string part) => $"x{row.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string R(int row, string part) => $"r{row.ToString(CultureInfo.InvariantCulture)}{part}";

    public static string Op1(string prefix, int row) => prefix + row.ToString(CultureInfo.InvariantCulture);

    public static SchemaEdit Read(DashboardForm form, string collection)
    {
        ArgumentNullException.ThrowIfNull(form);
        var fields = new List<SchemaEditField>();
        for (var i = 0; i < Count(form[FieldCount], SchemaEdit.MaxFields); i++)
        {
            fields.Add(new SchemaEditField(
                form[F(i, "n")],
                form[F(i, "t")] is { Length: > 0 } type ? type : nameof(FieldType.Text),
                Flag(form, F(i, "r")),
                Flag(form, F(i, "u")),
                Flag(form, F(i, "s")),
                form.Raw(F(i, "d")),
                form[F(i, "lo")],
                form[F(i, "hi")],
                form[F(i, "ln")],
                form[F(i, "lx")],
                form.Raw(F(i, "a")).Trim(),
                form[F(i, "rc")],
                form[F(i, "od")] is { Length: > 0 } onDelete ? onDelete : nameof(OnDeleteAction.Restrict),
                form[F(i, "o")],
                Flag(form, F(i, "x"))));
        }

        var indexes = new List<SchemaEditIndex>();
        for (var i = 0; i < Count(form[IndexCount], 64); i++)
        {
            indexes.Add(new SchemaEditIndex(form[X(i, "n")], form[X(i, "f")], Flag(form, X(i, "u")), form[X(i, "o")], Flag(form, X(i, "x"))));
        }

        var relations = new List<SchemaEditRelation>();
        for (var i = 0; i < Count(form[RelationCount], 64); i++)
        {
            relations.Add(new SchemaEditRelation(
                form[R(i, "n")],
                form[R(i, "t")],
                form[R(i, "l")],
                form[R(i, "tf")] is { Length: > 0 } targetField ? targetField : "id",
                Flag(form, R(i, "m")),
                form[R(i, "o")],
                Flag(form, R(i, "x"))));
        }

        var previous = Enumerable.Range(0, fields.Count).Select(i => form[F(i, "p")]).ToArray();
        return Remap(new SchemaEdit(collection, form[BaseKey], fields, indexes, relations), previous) with
        {
            BaseSchema = SchemaEdit.ParseBase(form.Raw(BaseSchemaKey), collection),
            Conflicts = SchemaEdit.ParseConflicts(form.Raw(ConflictsKey)),
        };
    }

    public static SchemaEdit Apply(SchemaEdit edit, string op, CollectionDefinition saved, string paste)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(saved);
        return op switch
        {
            AddField or AddFieldAfter when edit.Fields.Count >= SchemaEdit.MaxFields => edit with { Notice = $"A collection can declare up to {SchemaEdit.MaxFields} fields." },
            AddField or AddFieldAfter => AppendField(edit),
            AddIndex => edit with { Indexes = [.. edit.Indexes, new SchemaEditIndex(string.Empty, string.Empty, false, string.Empty, false)], Focus = $"x{edit.Indexes.Count}f" },
            AddRelation => edit with { Relations = [.. edit.Relations, new SchemaEditRelation(string.Empty, string.Empty, string.Empty, "id", false, string.Empty, false)], Focus = $"r{edit.Relations.Count}n" },
            Discard => SchemaEdit.From(saved),
            Review => edit with { Reviewing = true },
            CloseReview => edit with { Reviewing = false },
            Paste => PasteFields(edit, paste),
            _ when Row(op, DropField) is { } row && row < edit.Fields.Count => DropFieldRow(edit, row),
            _ when Row(op, KeepField) is { } row && row < edit.Fields.Count => edit with { Fields = Replace(edit.Fields, row, edit.Fields[row] with { Removed = false }), Focus = $"f{row}n" },
            _ when Row(op, RevertField) is { } row && row < edit.Fields.Count => RevertFieldRow(edit, row, saved),
            _ when Row(op, KeepTheirs) is { } row && row < edit.Fields.Count => SchemaEditMerge.KeepTheirs(edit, row),
            _ when Row(op, KeepMine) is { } row && row < edit.Fields.Count => SchemaEditMerge.KeepMine(edit, row),
            _ when Row(op, DropIndex) is { } row && row < edit.Indexes.Count => edit.Indexes[row].IsNew
                ? edit with { Indexes = [.. edit.Indexes.Where((_, i) => i != row)] }
                : edit with { Indexes = Replace(edit.Indexes, row, edit.Indexes[row] with { Removed = true }) },
            _ when Row(op, KeepIndex) is { } row && row < edit.Indexes.Count => edit with { Indexes = Replace(edit.Indexes, row, edit.Indexes[row] with { Removed = false }) },
            _ when Row(op, DropRelation) is { } row && row < edit.Relations.Count => edit.Relations[row].IsNew
                ? edit with { Relations = [.. edit.Relations.Where((_, i) => i != row)] }
                : edit with { Relations = Replace(edit.Relations, row, edit.Relations[row] with { Removed = true }) },
            _ when Row(op, KeepRelation) is { } row && row < edit.Relations.Count => edit with { Relations = Replace(edit.Relations, row, edit.Relations[row] with { Removed = false }) },
            _ => edit,
        };
    }

    private static SchemaEdit AppendField(SchemaEdit edit)
    {
        var last = edit.Fields.LastOrDefault(static field => field.IsNew && !field.Removed);
        var type = last is { Name.Length: 0 } ? last.Type : nameof(FieldType.Text);
        if (last is { Name.Length: 0 })
        {
            return edit with { Focus = $"f{edit.Fields.Count - 1}n" };
        }

        return edit with { Fields = [.. edit.Fields, SchemaEditField.Blank(type)], Focus = $"f{edit.Fields.Count}n" };
    }

    private static SchemaEdit DropFieldRow(SchemaEdit edit, int row)
    {
        var field = edit.Fields[row];
        if (field.IsNew)
        {
            var fields = edit.Fields.Where((_, i) => i != row).ToArray();
            return edit with { Fields = fields, Focus = fields.Length == 0 ? "add-field" : $"f{Math.Min(row, fields.Length - 1)}n" };
        }

        return edit with { Fields = Replace(edit.Fields, row, field with { Removed = true }), Focus = $"keep-{row}" };
    }

    private static SchemaEdit RevertFieldRow(SchemaEdit edit, int row, CollectionDefinition saved)
    {
        var field = edit.Fields[row];
        var original = saved.Fields.FirstOrDefault(candidate => string.Equals(candidate.Name, field.Origin, StringComparison.Ordinal));
        if (original is null)
        {
            return edit;
        }

        var restored = SchemaEditField.From(original);
        var fields = Replace(edit.Fields, row, restored);
        return Remap(edit with { Fields = fields, Focus = $"f{row}n" }, [.. edit.Fields.Select(static item => item.Name)]);
    }

    private static SchemaEdit PasteFields(SchemaEdit edit, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return edit with { Notice = "Paste a JSON array of fields first, for example [{\"name\": \"title\", \"type\": \"Text\"}]." };
        }

        return SchemaForms.Fields(json) switch
        {
            IReadOnlyList<FieldDefinition> parsed when edit.Fields.Count + parsed.Count > SchemaEdit.MaxFields =>
                edit with { Notice = $"That would make {edit.Fields.Count + parsed.Count} fields. A collection can declare up to {SchemaEdit.MaxFields}." },
            IReadOnlyList<FieldDefinition> parsed => edit with
            {
                Fields = [.. edit.Fields.Where(static field => !(field.IsNew && field.Name.Length == 0)), .. parsed.Select(static field => SchemaEditField.From(field) with { Origin = string.Empty })],
                Notice = parsed.Count == 1 ? "Added 1 field from JSON." : $"Added {parsed.Count} fields from JSON.",
            },
            SchemaInputInvalid invalid => edit with { Notice = $"{invalid.Message} Expected a JSON array such as [{{\"name\": \"title\", \"type\": \"Text\", \"required\": true}}]." },
        };
    }

    public static SchemaEdit Remap(SchemaEdit edit, IReadOnlyList<string> previous)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(previous);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < edit.Fields.Count && i < previous.Count; i++)
        {
            var field = edit.Fields[i];
            if (!field.Removed && previous[i] is { Length: > 0 } before && field.Name.Length > 0 && !string.Equals(before, field.Name, StringComparison.Ordinal))
            {
                renames[before] = field.Name;
            }
        }

        if (renames.Count == 0)
        {
            return edit;
        }

        string Path(string path)
        {
            var dot = path.IndexOf('.', StringComparison.Ordinal);
            var head = dot < 0 ? path : path[..dot];
            return renames.TryGetValue(head, out var renamed) ? renamed + (dot < 0 ? string.Empty : path[dot..]) : path;
        }

        return edit with
        {
            Indexes = [.. edit.Indexes.Select(index => index.Removed ? index : index with { Fields = string.Join(", ", SchemaForms.List(index.Fields).Select(Path)) })],
            Relations = [.. edit.Relations.Select(relation => relation.Removed ? relation : relation with { LocalField = Path(relation.LocalField) })],
        };
    }

    private static IReadOnlyList<T> Replace<T>(IReadOnlyList<T> items, int row, T item) =>
        [.. items.Select((existing, i) => i == row ? item : existing)];

    private static int? Row(string op, string prefix) =>
        op.StartsWith(prefix, StringComparison.Ordinal)
        && int.TryParse(op.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var row)
            ? row
            : null;

    private static int Count(string raw, int max) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? Math.Clamp(count, 0, max) : 0;

    private static bool Flag(DashboardForm form, string name) => SchemaForms.Flag(form, name);
}
