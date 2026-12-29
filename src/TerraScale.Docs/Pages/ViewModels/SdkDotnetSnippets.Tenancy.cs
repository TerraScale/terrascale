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

    public const string TenantRuntimeKey = """
        var runtime = await client.Projects.CreateApiKeyAsync(projectId, new CreateApiKeyRequest("customers-runtime")
        {
            Scopes = ["db:read", "db:write", "live:subscribe"],
            Tenants = ApiKeyTenants.Choose(types: ["organization"]),
            ProjectDatabases = false,
        });

        using var server = new TerraScaleClient(new Uri("https://terrascale.tech"), runtimeSecret);
        var minter = await TenantTokenMinter.CreateAsync(server, runtimeSecret) switch
        {
            TenantTokenMinter ready => ready,
            TenantTokenMinterUnavailable unavailable => throw new InvalidOperationException(unavailable.Reason),
            ApiFailure failure => throw new InvalidOperationException($"{failure.Code}: {failure.Message}"),
        };

        using var customer = server.ForTenant(minter, tenantId, lifetime: TimeSpan.FromMinutes(5));
        var orders = customer.Database(projectId, customerDatabase).Collection("orders");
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

    public const string PersonalDatabase = """
        var message = await tenancy.GetPersonalDatabaseAsync("notes", signedInUserId) switch
        {
            DatabaseInfo info => await SaveFirstNoteAsync(tenancy.Database(info)),
            ApiFailure failure when failure.Code == ApiErrorCodes.PersonalDatabasePending =>
                $"Still setting up. Retry in {failure.RetryAfterSeconds ?? 5} s.",
            ApiFailure failure when failure.Code is ApiErrorCodes.PersonalDatabasesDisabled or ApiErrorCodes.PersonalDatabaseBlocked =>
                $"Check tenancy settings and free database slots: {failure.Message}",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        };

        static async Task<string> SaveFirstNoteAsync(DatabaseClient personal)
        {
            await personal.Collection("notes").InsertAsync(new JsonObject { ["title"] = "First note" });
            return $"Saved to {personal.Name}";
        }
        """;

    public const string TenancyDelete = """
        Console.WriteLine(await tenancy.DeleteTenantAsync(tenantId) switch
        {
            DeletedResponse => "Deleted.",
            ApiFailure failure when failure.Code == ApiErrorCodes.TenantNotFound => "Already deleted.",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });
        """;

    public const string ProvisioningIssues = """
        var issues = await tenancy.ListProvisioningIssuesAsync(new PageOptions(Limit: 50)) switch
        {
            ProvisioningIssuePage page => page.Items,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        foreach (var issue in issues)
        {
            Console.WriteLine($"{issue.DisplayName}: {issue.Reason} after {issue.Attempts} attempts, next {issue.NextAttemptAt:u}");
            Console.WriteLine(await tenancy.RetryProvisioningAsync(issue.Id) switch
            {
                ProvisioningIssue queued => $"{queued.Id} is {queued.State}",
                ApiFailure failure => $"{failure.Code}: {failure.Message}",
            });
        }
        """;

    public const string RolloutJobs = """
        var selector = new SchemaRolloutJobRequest("workspace", 2, Environment: "production", FromVersion: 1);
        var preview = Created(await tenancy.CreateSchemaRolloutJobAsync(selector));
        Console.WriteLine($"Preview {preview.Id}: {preview.State}");

        var jobs = await tenancy.ListSchemaRolloutJobsAsync(new PageOptions(Limit: 20)) switch
        {
            SchemaRolloutJobPage page => page.Items,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        foreach (var job in jobs)
        {
            Console.WriteLine($"{job.Id} {job.State}: {job.Applied} applied, {job.Pending} pending, {job.Blocked} blocked, {job.Failed} failed of {job.Processed}");
        }

        var rollout = Created(await tenancy.CreateSchemaRolloutJobAsync(selector with { Preview = false }));
        Controlled(await tenancy.PauseSchemaRolloutJobAsync(rollout.Id));
        Controlled(await tenancy.ResumeSchemaRolloutJobAsync(rollout.Id));

        static SchemaRolloutJob Controlled(ControlSchemaRolloutJobOutcome outcome) => outcome switch
        {
            SchemaRolloutJob job => job,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        static SchemaRolloutJob Created(CreateSchemaRolloutJobOutcome outcome) => outcome switch
        {
            SchemaRolloutJob job => job,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        """;

    public const string DirectoryAcrossTenants = """
        var outdated = await tenancy.ListDatabaseDirectoryAsync(new DatabaseDirectoryQuery(
            Search: "main",
            Limit: 50,
            AcrossTenants: true,
            Template: "workspace",
            Version: 1)) switch
        {
            DatabaseDirectoryPage page => page.Items,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        foreach (var entry in outdated)
        {
            Console.WriteLine($"{entry.TenantDisplayName} ({entry.TenantType}) {entry.Database.Name}: {entry.StorageState}");
        }

        var pinned = await tenancy.ResolveDatabasesAsync([.. outdated.Take(TenancyClient.MaxResolvedDatabases).Select(static entry => entry.Database.Name)]);
        """;
}
