namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string TenancyTemplate = """
        var tenancy = client.Tenancy(projectId);

        var workspace = new SchemaTemplateRequest("workspace", 1,
        [
            new CollectionSchemaBuilder()
                .StrictSchema()
                .Text("name", required: true, maxLength: 120)
                .Text("owner_user_id", required: true)
                .Build("projects"),
            new CollectionSchemaBuilder()
                .StrictSchema()
                .Text("title", required: true, maxLength: 200)
                .Bool("done", defaultValue: "false")
                .Ref("project_id", "projects", OnDeleteAction.Cascade, required: true)
                .Build("tasks"),
        ]);

        var published = await tenancy.CreateSchemaTemplateAsync(workspace);
        var stored = await tenancy.GetSchemaTemplateAsync("workspace", 1);
        Console.WriteLine(stored switch
        {
            SchemaTemplateInfo template => $"{template.Name} v{template.Version}: {template.Collections.Count} collections",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });
        """;

    public const string TenancyTypes = """
        var settings = await tenancy.UpdateSettingsAsync(new TenancySettings(
            PersonalDatabases: false,
            Types:
            [
                new TenantTypeDefinition(
                    "organization",
                    "Organization",
                    Fields: [new TenantFieldDefinition("plan", "text")],
                    Databases: [new TenantDatabaseSpec("main", Template: "workspace", Version: 1)]),
            ]));
        """;

    public const string TenancyProvision = """
        var provisioned = await tenancy.ProvisionTenantDatabaseAsync(
            new EnsureTenantRequest("organization", organizationId, organizationName, new Dictionary<string, string> { ["plan"] = "pro" }),
            new TenantDatabaseSpec("main", Template: "workspace", Version: 1));

        var (tenantId, orgDb) = provisioned switch
        {
            ProvisionedTenantDatabase ready => (ready.Tenant.Id, tenancy.Database(ready.Database)),
            ApiFailure failure => throw new InvalidOperationException($"{failure.Code}: {failure.Message}"),
        };

        await orgDb.Collection("projects").InsertAsync(new JsonObject
        {
            ["name"] = "Launch",
            ["owner_user_id"] = userId,
        });
        """;

    public const string TenancyRollout = """
        var next = workspace with
        {
            Version = 2,
            Collections = [.. workspace.Collections, new CollectionSchemaBuilder().Schemaless().Build("activity")],
        };
        await tenancy.CreateSchemaTemplateAsync(next);

        List<string> targets = [];
        string? cursor = null;
        do
        {
            var directory = PageOrThrow(await tenancy.ListDatabaseDirectoryAsync(new DatabaseDirectoryQuery(TenantId: tenantId, Limit: 200, Cursor: cursor)));
            targets.AddRange(directory.Items
                .Where(static entry => entry.Database.Tenant is { Template: "workspace", Version: < 2 })
                .Select(static entry => entry.Database.Name));
            cursor = directory.NextCursor;
        }
        while (cursor is not null);

        foreach (var batch in targets.Chunk(25))
        {
            var review = ItemsOrThrow(await tenancy.PreviewSchemaRolloutAsync("workspace", 2, batch));
            foreach (var item in review.Where(static item => item.State is "blocked" or "failed"))
            {
                Console.WriteLine($"{item.Database}: {item.Error} {string.Join("; ", item.Changes)}");
            }

            string[] ready = [.. review.Where(static item => item.State is "planned" or "pending").Select(static item => item.Database)];
            if (ready.Length > 0)
            {
                var applied = ItemsOrThrow(await tenancy.ApplySchemaRolloutAsync("workspace", 2, ready));
                Console.WriteLine($"{applied.Count(static item => item.State == "applied")} of {ready.Length} applied");
            }
        }

        static DatabaseDirectoryPage PageOrThrow(ListDatabaseDirectoryOutcome outcome) => outcome switch
        {
            DatabaseDirectoryPage page => page,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        static IReadOnlyList<SchemaRolloutItem> ItemsOrThrow(RolloutSchemaOutcome outcome) => outcome switch
        {
            SchemaRolloutResult result => result.Items,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        """;

    public const string ConsolePreferences = """
        using var console = new TerraScaleClient(new Uri("https://terrascale.tech"), sessionToken);

        await console.Projects.PinDatabaseAsync(projectId, orgDb.Name);
        await console.Projects.SetDirectoryFilterAsync(projectId, new DirectoryViewFilter(Environment: "production", Service: "app"));

        var preferences = await console.Projects.GetDashboardPreferencesAsync(projectId);
        Console.WriteLine(preferences switch
        {
            DashboardPreferenceState state => $"{state.Pins.Count} pinned, {state.Recents.Count} recent",
            ApiFailure failure => failure.Message,
        });
        """;
}
