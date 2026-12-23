using TerraScale.Dashboard.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public enum SchemaChangeKind
{
    AddField,
    DropField,
    ReplaceField,
    CreateIndex,
    DropIndex,
    RebuildIndex,
    AddRelation,
    DropRelation,
    RebuildRelation,
}

public sealed record SchemaChange(
    int Id,
    SchemaChangeKind Kind,
    string Subject,
    string Title,
    IReadOnlyList<string> Details,
    bool Destructive,
    string Row,
    string LosesValuesOf,
    FieldDefinition? Added);

public readonly record struct DropRelationCall(string Name);

public readonly record struct DropIndexCall(string Name);

public readonly record struct DropFieldCall(string Name);

public readonly record struct AddFieldCall(FieldDefinition Field);

public readonly record struct CreateIndexCall(string Name, IReadOnlyList<string> Fields, bool Unique);

public readonly record struct AddRelationCall(RelationDefinition Relation);

public readonly union SchemaCallAction(DropRelationCall, DropIndexCall, DropFieldCall, AddFieldCall, CreateIndexCall, AddRelationCall);

public sealed record SchemaCall(int Change, int Phase, SchemaCallAction Action);

public sealed record SchemaPlan(
    IReadOnlyList<SchemaChange> Changes,
    IReadOnlyList<SchemaCall> Calls,
    IReadOnlyList<SchemaProblem> Problems)
{
    public static readonly SchemaPlan Empty = new([], [], []);

    public bool HasChanges => Changes.Count > 0;

    public bool Destructive => Changes.Any(static change => change.Destructive);

    public string? ProblemFor(string target) => Problems.FirstOrDefault(problem => string.Equals(problem.Target, target, StringComparison.Ordinal))?.Message;

    public SchemaChange? ChangeFor(string row) => Changes.FirstOrDefault(change => string.Equals(change.Row, row, StringComparison.Ordinal));

    public string Hash(string fingerprint)
    {
        var parts = Calls.Select(static call => call.Action switch
        {
            DropRelationCall drop => $"dr:{drop.Name}",
            DropIndexCall drop => $"di:{drop.Name}",
            DropFieldCall drop => $"df:{drop.Name}",
            AddFieldCall add => $"af:{JsonSerializer.Serialize(add.Field, DashboardJson.Options)}",
            CreateIndexCall create => $"ci:{create.Name}:{string.Join(',', create.Fields)}:{create.Unique}",
            AddRelationCall add => $"ar:{JsonSerializer.Serialize(add.Relation, DashboardJson.Options)}",
        });
        var text = fingerprint + "|" + string.Join("|", parts);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}

public static class SchemaPlanner
{
    private const int DropRelations = 0;
    private const int DropIndexes = 1;
    private const int DropFields = 2;
    private const int AddFields = 3;
    private const int CreateIndexes = 4;
    private const int AddRelations = 5;

    public static SchemaPlan Plan(SchemaEdit edit, CollectionDefinition saved, IReadOnlyList<CollectionDefinition> collections)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(collections);
        var names = collections.Select(static collection => collection.Name).ToHashSet(StringComparer.Ordinal);
        var problems = new List<SchemaProblem>();
        var changes = new List<SchemaChange>();
        var calls = new List<SchemaCall>();
        var savedFields = saved.Fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var desiredNames = new HashSet<string>(StringComparer.Ordinal);

        int Change(SchemaChangeKind kind, string subject, string title, IReadOnlyList<string> details, bool destructive, string row, string loses = "", FieldDefinition? added = null)
        {
            var id = changes.Count;
            changes.Add(new SchemaChange(id, kind, subject, title, details, destructive, row, loses, added));
            return id;
        }

        for (var i = 0; i < edit.Fields.Count; i++)
        {
            var row = edit.Fields[i];
            if (!row.IsNew && edit.Conflicts.FirstOrDefault(conflict => string.Equals(conflict.Field, row.Origin, StringComparison.Ordinal)) is { } conflict)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.F(i, "n"), SchemaEditMerge.Describe(conflict, row)));
            }
        }

        for (var i = 0; i < edit.Fields.Count; i++)
        {
            var row = edit.Fields[i];
            if (row.Removed)
            {
                continue;
            }

            if (row.Name.Length > 0 && !desiredNames.Add(row.Name))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.F(i, "n"), $"Another field is already named {row.Name}. Choose a different name."));
            }

            if (row.IsNew && saved.Mode == CollectionMode.Schemaless)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.F(i, "n"), "This collection is schemaless, so it can't declare fields. Create a Hybrid or Schema collection to check fields."));
            }
        }

        for (var i = 0; i < edit.Fields.Count; i++)
        {
            var row = edit.Fields[i];
            var rowKey = $"f{i}";
            savedFields.TryGetValue(row.Origin, out var original);
            if (row.Removed)
            {
                if (original is null)
                {
                    continue;
                }

                if (original.Type == FieldType.Ref)
                {
                    problems.Add(new SchemaProblem(SchemaEditForm.F(i, "n"), $"Reference fields can't be removed yet. Keep {original.Name} to continue."));
                    continue;
                }

                touched.Add(original.Name);
                var id = Change(SchemaChangeKind.DropField, original.Name, $"Remove {original.Name}", [], true, rowKey, original.Name);
                calls.Add(new SchemaCall(id, DropFields, new DropFieldCall(original.Name)));
                continue;
            }

            if ((row.IsNew && row.Name.Length == 0) || (original is not null && row == SchemaEditField.From(original)))
            {
                continue;
            }

            var check = SchemaEditRules.Check(row, i, existingCollection: true, names, out var parsed, original);
            problems.AddRange(check);
            if (parsed is null)
            {
                continue;
            }

            if (original is null)
            {
                var id = Change(SchemaChangeKind.AddField, parsed.Name, $"Add {parsed.Name}", [Describe(parsed)], false, rowKey, added: parsed);
                calls.Add(new SchemaCall(id, AddFields, new AddFieldCall(parsed)));
                continue;
            }

            if (SchemaEditRules.Same(original, parsed))
            {
                continue;
            }

            if (original.Type == FieldType.Ref)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.F(i, "n"), $"Reference fields can't be changed yet. Undo the changes to {original.Name} to continue."));
                continue;
            }

            touched.Add(original.Name);
            var renamed = !string.Equals(original.Name, parsed.Name, StringComparison.Ordinal);
            var title = renamed ? $"Rename {original.Name} to {parsed.Name}" : $"Change {original.Name}";
            var replace = Change(SchemaChangeKind.ReplaceField, original.Name, title, SchemaEditRules.Differences(original, parsed), true, rowKey, original.Name, parsed);
            calls.Add(new SchemaCall(replace, DropFields, new DropFieldCall(original.Name)));
            calls.Add(new SchemaCall(replace, AddFields, new AddFieldCall(parsed)));
        }

        var declared = saved.Mode == CollectionMode.Schema
            ? desiredNames.Concat(SchemaEditRules.SystemFields).ToHashSet(StringComparer.Ordinal)
            : null;
        PlanIndexes(edit, saved, touched, declared, problems, calls, Change);
        PlanRelations(edit, saved, names, touched, declared, problems, calls, Change);
        foreach (var other in collections)
        {
            foreach (var inbound in other.Relations.Where(relation => string.Equals(relation.TargetCollection, saved.Name, StringComparison.Ordinal)))
            {
                var head = inbound.TargetField.Split('.')[0];
                if (touched.Contains(head))
                {
                    var row = edit.Fields.Select((field, index) => (field, index)).FirstOrDefault(pair => string.Equals(pair.field.Origin, head, StringComparison.Ordinal));
                    problems.Add(new SchemaProblem(
                        SchemaEditForm.F(row.field is null ? 0 : row.index, "n"),
                        $"The relation {inbound.Name} in {other.Name} points at {head}. Remove that relation in {other.Name} first, or keep {head} as it is."));
                }
            }
        }

        var ordered = calls.Select((call, order) => (call, order)).OrderBy(static pair => pair.call.Phase).ThenBy(static pair => pair.order).Select(static pair => pair.call).ToArray();
        return new SchemaPlan(changes, ordered, problems);
    }

    private static void PlanIndexes(
        SchemaEdit edit,
        CollectionDefinition saved,
        HashSet<string> touched,
        HashSet<string>? declared,
        List<SchemaProblem> problems,
        List<SchemaCall> calls,
        Func<SchemaChangeKind, string, string, IReadOnlyList<string>, bool, string, string, FieldDefinition?, int> change)
    {
        var savedIndexes = saved.Indexes.ToDictionary(static index => index.Name, StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < edit.Indexes.Count; i++)
        {
            var row = edit.Indexes[i];
            var rowKey = $"x{i}";
            savedIndexes.TryGetValue(row.Origin, out var original);
            if (row.Removed)
            {
                if (original is not null)
                {
                    var id = change(SchemaChangeKind.DropIndex, original.Name, $"Remove index {original.Name}", ["Queries that used it may get slower. No document changes."], false, rowKey, string.Empty, null);
                    calls.Add(new SchemaCall(id, DropIndexes, new DropIndexCall(original.Name)));
                }

                continue;
            }

            var fields = SchemaForms.List(row.Fields).Distinct(StringComparer.Ordinal).ToArray();
            if (row.IsNew && row.Name.Length == 0 && fields.Length == 0)
            {
                continue;
            }

            var before = problems.Count;
            if (!SchemaForms.IsName(row.Name))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.X(i, "n"), row.Name.Length == 0 ? "Give the index a name, for example by_status." : "Start with a letter and use only lowercase letters, digits and _ (for example by_status)."));
            }
            else if (!names.Add(row.Name))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.X(i, "n"), $"Another index is already named {row.Name}."));
            }

            if (fields.Length == 0)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.X(i, "f"), "List at least one field, for example status or status, createdAt."));
            }
            else if (fields.FirstOrDefault(field => !FieldPaths.IsValid(field)) is { } invalid)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.X(i, "f"), $"{invalid} is not a field path. {FieldPaths.Rule}"));
            }
            else if (declared is not null && fields.FirstOrDefault(field => !declared.Contains(field.Split('.')[0])) is { } unknown)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.X(i, "f"), $"There is no field named {unknown}. Add the field first, or remove it from this index."));
            }

            if (problems.Count > before)
            {
                continue;
            }

            var create = new CreateIndexCall(row.Name, fields, row.Unique);
            var summary = $"On {string.Join(", ", fields)}{(row.Unique ? ", unique" : string.Empty)}";
            if (original is null)
            {
                var id = change(SchemaChangeKind.CreateIndex, row.Name, $"Add index {row.Name}", [summary, "Builds from every document. Unique indexes fail if two documents share a value."], false, rowKey, string.Empty, null);
                calls.Add(new SchemaCall(id, CreateIndexes, create));
                continue;
            }

            var same = string.Equals(original.Name, row.Name, StringComparison.Ordinal) && original.Unique == row.Unique && original.Fields.SequenceEqual(fields, StringComparer.Ordinal);
            var dependent = original.Fields.Any(field => touched.Contains(field.Split('.')[0]));
            if (same && !dependent)
            {
                continue;
            }

            var reason = same ? "Rebuilt because a field it uses is changing." : summary;
            var rebuild = change(SchemaChangeKind.RebuildIndex, original.Name, same ? $"Rebuild index {original.Name}" : $"Change index {original.Name}", [reason], false, rowKey, string.Empty, null);
            calls.Add(new SchemaCall(rebuild, DropIndexes, new DropIndexCall(original.Name)));
            calls.Add(new SchemaCall(rebuild, CreateIndexes, create));
        }

        foreach (var index in saved.Indexes.Where(index => !edit.Indexes.Any(row => string.Equals(row.Origin, index.Name, StringComparison.Ordinal))))
        {
            var id = change(SchemaChangeKind.DropIndex, index.Name, $"Remove index {index.Name}", ["It is not in the editor any more."], false, string.Empty, string.Empty, null);
            calls.Add(new SchemaCall(id, DropIndexes, new DropIndexCall(index.Name)));
        }
    }

    private static void PlanRelations(
        SchemaEdit edit,
        CollectionDefinition saved,
        HashSet<string> collections,
        HashSet<string> touched,
        HashSet<string>? declared,
        List<SchemaProblem> problems,
        List<SchemaCall> calls,
        Func<SchemaChangeKind, string, string, IReadOnlyList<string>, bool, string, string, FieldDefinition?, int> change)
    {
        var savedRelations = saved.Relations.ToDictionary(static relation => relation.Name, StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < edit.Relations.Count; i++)
        {
            var row = edit.Relations[i];
            var rowKey = $"r{i}";
            savedRelations.TryGetValue(row.Origin, out var original);
            if (row.Removed)
            {
                if (original is not null)
                {
                    var id = change(SchemaChangeKind.DropRelation, original.Name, $"Remove relation {original.Name}", [$"Queries can no longer include {original.Name}. No document changes."], false, rowKey, string.Empty, null);
                    calls.Add(new SchemaCall(id, DropRelations, new DropRelationCall(original.Name)));
                }

                continue;
            }

            if (row.IsNew && row.Name.Length == 0 && row.Target.Length == 0 && row.LocalField.Length == 0)
            {
                continue;
            }

            var before = problems.Count;
            if (!SchemaForms.IsName(row.Name))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "n"), row.Name.Length == 0 ? "Give the relation a name, for example customer." : "Start with a letter and use only lowercase letters, digits and _ (for example customer)."));
            }
            else if (!names.Add(row.Name))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "n"), $"Another relation is already named {row.Name}."));
            }

            if (row.Target.Length == 0)
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "t"), "Choose the collection it points to."));
            }
            else if (!collections.Contains(row.Target))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "t"), $"There is no collection named {row.Target}."));
            }

            if (!FieldPaths.IsValid(row.LocalField))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "l"), row.LocalField.Length == 0 ? "Choose the field in this collection that holds the link, for example customer_id." : $"{row.LocalField} is not a field path. {FieldPaths.Rule}"));
            }
            else if (declared is not null && !declared.Contains(row.LocalField.Split('.')[0]))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "l"), $"There is no field named {row.LocalField}. Add it first."));
            }

            if (!FieldPaths.IsValid(row.TargetField))
            {
                problems.Add(new SchemaProblem(SchemaEditForm.R(i, "tf"), $"{row.TargetField} is not a field path. Use id to match document IDs."));
            }

            if (problems.Count > before)
            {
                continue;
            }

            var relation = new RelationDefinition(row.Name, row.Target, row.LocalField, row.TargetField, row.Many);
            var summary = $"{row.LocalField} → {row.Target}.{row.TargetField}, {(row.Many ? "many" : "one")}";
            if (original is null)
            {
                var id = change(SchemaChangeKind.AddRelation, row.Name, $"Add relation {row.Name}", [summary, $"Queries can include {row.Name}. No document changes."], false, rowKey, string.Empty, null);
                calls.Add(new SchemaCall(id, AddRelations, new AddRelationCall(relation)));
                continue;
            }

            var same = original == relation;
            var dependent = touched.Contains(original.LocalField.Split('.')[0]);
            if (same && !dependent)
            {
                continue;
            }

            var rebuild = change(SchemaChangeKind.RebuildRelation, original.Name, same ? $"Rebuild relation {original.Name}" : $"Change relation {original.Name}", [same ? "Rebuilt because a field it uses is changing." : summary], false, rowKey, string.Empty, null);
            calls.Add(new SchemaCall(rebuild, DropRelations, new DropRelationCall(original.Name)));
            calls.Add(new SchemaCall(rebuild, AddRelations, new AddRelationCall(relation)));
        }

        foreach (var relation in saved.Relations.Where(relation => !edit.Relations.Any(row => string.Equals(row.Origin, relation.Name, StringComparison.Ordinal))))
        {
            var id = change(SchemaChangeKind.DropRelation, relation.Name, $"Remove relation {relation.Name}", ["It is not in the editor any more."], false, string.Empty, string.Empty, null);
            calls.Add(new SchemaCall(id, DropRelations, new DropRelationCall(relation.Name)));
        }
    }

    public static string Describe(FieldDefinition field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var parts = new List<string> { SchemaEditText.TypeName(field.Type) };
        if (field.Type == FieldType.Ref && field.RefCollection is { Length: > 0 } target)
        {
            parts[0] = $"Reference to {target}";
        }

        if (field.Required)
        {
            parts.Add("required");
        }

        if (field.Unique)
        {
            parts.Add("unique");
        }

        if (field.Searchable)
        {
            parts.Add("searchable");
        }

        if (field.DefaultValue is { Length: > 0 } value)
        {
            parts.Add($"default {value}");
        }

        if (SchemaEditText.Rules(field) is { Length: > 0 } rules)
        {
            parts.Add(rules);
        }

        return string.Join(", ", parts);
    }
}
