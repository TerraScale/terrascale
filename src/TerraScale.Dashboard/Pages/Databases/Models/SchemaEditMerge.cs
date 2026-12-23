namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class SchemaEditMerge
{
    public static SchemaEdit Rebase(SchemaEdit edit, CollectionDefinition latest)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(latest);
        var fingerprint = SchemaEdit.Fingerprint(latest);
        if (string.Equals(edit.Base, fingerprint, StringComparison.Ordinal))
        {
            return edit with { BaseSchema = latest };
        }

        var basis = edit.BaseSchema ?? latest;
        var baseFields = basis.Fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
        var latestFields = latest.Fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
        var conflicts = edit.Conflicts.Where(conflict => edit.Fields.Any(row => string.Equals(row.Origin, conflict.Field, StringComparison.Ordinal))).ToList();
        var fields = new List<SchemaEditField>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in edit.Fields)
        {
            if (row.IsNew)
            {
                if (!row.Removed && row.Name.Length > 0 && latestFields.TryGetValue(row.Name, out var same) && !baseFields.ContainsKey(row.Name) && Matches(row, same))
                {
                    fields.Add(SchemaEditField.From(same));
                    claimed.Add(same.Name);
                    continue;
                }

                fields.Add(row);
                continue;
            }

            var before = baseFields.TryGetValue(row.Origin, out var b) ? SchemaEditField.From(b) : null;
            var now = latestFields.TryGetValue(row.Origin, out var l) ? SchemaEditField.From(l) : null;
            var untouched = before is not null && row == before;
            if (now is null)
            {
                if (!row.Removed && row.Name.Length > 0 && latestFields.TryGetValue(row.Name, out var moved) && Matches(row, moved))
                {
                    fields.Add(SchemaEditField.From(moved));
                    claimed.Add(moved.Name);
                    continue;
                }

                if (untouched || row.Removed || before is null)
                {
                    continue;
                }

                fields.Add(row);
                Mark(conflicts, row.Origin, null);
                continue;
            }

            claimed.Add(now.Origin);
            fields.Add(untouched ? now : row);
            if (!untouched && before is not null && row != now && now != before)
            {
                Mark(conflicts, row.Origin, now);
            }
        }

        foreach (var field in latest.Fields.Where(field => !claimed.Contains(field.Name) && !baseFields.ContainsKey(field.Name)))
        {
            fields.Add(SchemaEditField.From(field));
        }

        var notes = new List<string>();
        var indexes = MergeLinks(
            edit.Indexes,
            basis.Indexes.ToDictionary(static index => index.Name, StringComparer.Ordinal),
            latest.Indexes.ToDictionary(static index => index.Name, StringComparer.Ordinal),
            SchemaEditIndex.From,
            static index => index.Origin,
            static index => index.Removed,
            static index => index.Name,
            notes);
        var relations = MergeLinks(
            edit.Relations,
            basis.Relations.ToDictionary(static relation => relation.Name, StringComparer.Ordinal),
            latest.Relations.ToDictionary(static relation => relation.Name, StringComparer.Ordinal),
            SchemaEditRelation.From,
            static relation => relation.Origin,
            static relation => relation.Removed,
            static relation => relation.Name,
            notes);
        var notice = conflicts.Count switch
        {
            0 => $"Someone changed {latest.Name} after you started editing. The list now shows their changes, and yours are still here.",
            1 => $"Someone changed {latest.Name} after you started editing. Their changes are shown and yours are kept. One field was changed by both of you: choose below which version to keep.",
            _ => $"Someone changed {latest.Name} after you started editing. Their changes are shown and yours are kept. {conflicts.Count} fields were changed by both of you: choose below which version to keep.",
        };
        if (notes.Count > 0)
        {
            notice += $" They also changed {string.Join(", ", notes)}, so your removal of it was dropped.";
        }

        return edit with
        {
            Base = fingerprint,
            BaseSchema = latest,
            Fields = fields,
            Indexes = indexes,
            Relations = relations,
            Conflicts = conflicts,
            Notice = edit.Notice.Length > 0 ? edit.Notice : notice,
        };
    }

    public static SchemaEdit KeepTheirs(SchemaEdit edit, int row)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var field = edit.Fields[row];
        if (edit.Conflicts.FirstOrDefault(conflict => string.Equals(conflict.Field, field.Origin, StringComparison.Ordinal)) is not { } conflict)
        {
            return edit;
        }

        var rest = edit.Conflicts.Where(item => item != conflict).ToArray();
        if (conflict.Theirs is not { } theirs)
        {
            var fields = edit.Fields.Where((_, i) => i != row).ToArray();
            return edit with { Fields = fields, Conflicts = rest, Focus = fields.Length == 0 ? "add-field" : $"f{Math.Min(row, fields.Length - 1)}n" };
        }

        var names = edit.Fields.Select(static item => item.Name).ToArray();
        var replaced = edit.Fields.Select((item, i) => i == row ? theirs : item).ToArray();
        return SchemaEditForm.Remap(edit with { Fields = replaced, Conflicts = rest, Focus = $"f{row}n" }, names);
    }

    public static SchemaEdit KeepMine(SchemaEdit edit, int row)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var field = edit.Fields[row];
        if (edit.Conflicts.FirstOrDefault(conflict => string.Equals(conflict.Field, field.Origin, StringComparison.Ordinal)) is not { } conflict)
        {
            return edit;
        }

        var rest = edit.Conflicts.Where(item => item != conflict).ToArray();
        var fields = conflict.Theirs is null
            ? edit.Fields.Select((item, i) => i == row ? item with { Origin = string.Empty } : item).ToArray()
            : edit.Fields;
        return edit with { Fields = fields, Conflicts = rest, Focus = $"f{row}n" };
    }

    public static string Describe(SchemaConflict conflict, SchemaEditField mine)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(mine);
        if (conflict.Theirs is not { } theirs)
        {
            return $"Someone removed or renamed {conflict.Field} after you started. Keep theirs drops your change to it; keep yours adds {Name(mine, conflict.Field)} back with your settings.";
        }

        if (mine.Removed)
        {
            return $"You remove {conflict.Field}, but someone changed it after you started: it is now {Summary(theirs)}. Keep theirs keeps the field; keep yours removes it.";
        }

        return $"Someone changed {conflict.Field} after you started: it is now {Summary(theirs)}. Keep theirs drops your change to it; keep yours applies your version over theirs.";
    }

    public static string Summary(SchemaEditField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var parts = new List<string> { SchemaEditText.TypeName(field.Type) };
        parts.Add(field.Required ? "required" : "optional");
        if (field.Unique)
        {
            parts.Add("unique");
        }

        if (field.Default.Length > 0)
        {
            parts.Add($"default {field.Default}");
        }

        if (SchemaEditText.RawRules(field) is { Length: > 0 } rules)
        {
            parts.Add(rules);
        }

        return string.Join(", ", parts);
    }

    private static string Name(SchemaEditField mine, string fallback) => mine.Name.Length > 0 ? mine.Name : fallback;

    private static bool Matches(SchemaEditField row, FieldDefinition saved) =>
        row with { Origin = string.Empty, Removed = false } == SchemaEditField.From(saved) with { Origin = string.Empty };

    private static void Mark(List<SchemaConflict> conflicts, string field, SchemaEditField? theirs)
    {
        conflicts.RemoveAll(conflict => string.Equals(conflict.Field, field, StringComparison.Ordinal));
        conflicts.Add(new SchemaConflict(field, theirs));
    }

    private static List<TRow> MergeLinks<TRow, TSaved>(
        IReadOnlyList<TRow> rows,
        Dictionary<string, TSaved> before,
        Dictionary<string, TSaved> now,
        Func<TSaved, TRow> from,
        Func<TRow, string> origin,
        Func<TRow, bool> removed,
        Func<TRow, string> name,
        List<string> notes)
        where TRow : IEquatable<TRow>
    {
        var result = new List<TRow>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = origin(row);
            if (key.Length == 0)
            {
                result.Add(row);
                continue;
            }

            if (!now.TryGetValue(key, out var latest))
            {
                continue;
            }

            claimed.Add(key);
            var current = from(latest);
            var unchangedByThem = before.TryGetValue(key, out var earlier) && from(earlier).Equals(current);
            if (removed(row) && unchangedByThem)
            {
                result.Add(row);
                continue;
            }

            if (removed(row))
            {
                notes.Add(name(row));
            }

            result.Add(current);
        }

        foreach (var (key, latest) in now)
        {
            if (!claimed.Contains(key) && !before.ContainsKey(key))
            {
                result.Add(from(latest));
            }
        }

        return result;
    }
}
