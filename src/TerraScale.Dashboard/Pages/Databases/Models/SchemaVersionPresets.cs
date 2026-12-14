namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaVersionPreset(string Key, string Label, string Description);

public static class SchemaVersionPresets
{
    public static IReadOnlyList<SchemaVersionPreset> All { get; } =
    [
        new("workspace", "Workspace", "Members, projects and tasks with references, cascades and indexes."),
        new("notes", "Notes", "Searchable notes with tags and a pinned index."),
    ];

    public static SchemaTemplateRequest? Create(string key) =>
        key switch
        {
            "workspace" => Workspace(),
            "notes" => Notes(),
            string => null,
        };

    private static SchemaTemplateRequest Workspace() =>
        new(
            "workspace",
            1,
            [
                new CreateCollectionRequest(
                    "members",
                    CollectionMode.Schema,
                    [
                        new FieldDefinition("email", FieldType.Text, Required: true, Unique: true, MaxLength: 320),
                        new FieldDefinition("name", FieldType.Text, MaxLength: 200),
                        new FieldDefinition("role", FieldType.Text, Required: true, DefaultValue: "member", AllowedValues: ["owner", "admin", "member"]),
                    ]),
                new CreateCollectionRequest(
                    "projects",
                    CollectionMode.Schema,
                    [
                        new FieldDefinition("name", FieldType.Text, Required: true, MaxLength: 200),
                        new FieldDefinition("owner_id", FieldType.Ref, RefCollection: "members", OnDelete: OnDeleteAction.SetNull),
                        new FieldDefinition("archived", FieldType.Bool, Required: true, DefaultValue: "false"),
                    ],
                    [new IndexDefinition("projects_owner", ["owner_id"])],
                    [new RelationDefinition("owner", "members", "owner_id")]),
                new CreateCollectionRequest(
                    "tasks",
                    CollectionMode.Schema,
                    [
                        new FieldDefinition("title", FieldType.Text, Required: true, MaxLength: 500),
                        new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
                        new FieldDefinition("done", FieldType.Bool, Required: true, DefaultValue: "false"),
                        new FieldDefinition("due_at", FieldType.DateTime),
                    ],
                    [new IndexDefinition("tasks_project_done", ["project_id", "done"])],
                    [new RelationDefinition("project", "projects", "project_id")]),
            ]);

    private static SchemaTemplateRequest Notes() =>
        new(
            "notes",
            1,
            [
                new CreateCollectionRequest(
                    "notes",
                    CollectionMode.Schema,
                    [
                        new FieldDefinition("title", FieldType.Text, Required: true, MaxLength: 300, Searchable: true),
                        new FieldDefinition("body", FieldType.Text, Searchable: true),
                        new FieldDefinition("pinned", FieldType.Bool, Required: true, DefaultValue: "false"),
                        new FieldDefinition("tags", FieldType.Json),
                    ],
                    [new IndexDefinition("notes_pinned", ["pinned"])]),
            ]);
}
