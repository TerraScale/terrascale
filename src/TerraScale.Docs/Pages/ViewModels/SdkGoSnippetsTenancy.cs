namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string TenantProvisioning = """
        admin, err := terrascale.NewClient(terrascale.ClientOptions{
            URL:    "https://terrascale.tech",
            APIKey: os.Getenv("TS_ADMIN_KEY"),
        })
        if err != nil {
            return err
        }
        tenancy := admin.Tenancy(os.Getenv("TS_PROJECT"))
        spec := terrascale.TenantDatabaseSpec{Name: "main", Template: "workspace", Version: terrascale.Int(1)}

        if _, err := tenancy.UpdateSettings(ctx, terrascale.TenancySettings{
            Types: []terrascale.TenantTypeDefinition{{
                Key:       "organization",
                Label:     "Organization",
                Fields:    []terrascale.TenantFieldDefinition{{Name: "plan", Type: "text", Required: true}},
                Databases: []terrascale.TenantDatabaseSpec{spec},
            }},
        }); err != nil {
            return err
        }

        provisioned, err := tenancy.ProvisionTenantDatabase(ctx,
            terrascale.EnsureTenantRequest{
                Type:        "organization",
                ExternalID:  membership.OrganizationID,
                DisplayName: membership.OrganizationName,
                Attributes:  map[string]string{"plan": membership.Plan},
            },
            spec,
        )
        if err != nil {
            return err
        }

        db := admin.DBFor(provisioned.Database)
        projects := terrascale.CollectionOf[Project](db, "projects")
        if _, err := projects.Insert(ctx, Project{Title: "Launch plan"}); err != nil {
            return err
        }
        fmt.Println(provisioned.Tenant.ID, provisioned.Database.Name)
        """;

    public const string SchemaRollout = """
        tenancy := admin.Tenancy(os.Getenv("TS_PROJECT"))

        owners := terrascale.DefineCollection("owners", terrascale.ModeSchema).
            Field("name", terrascale.Text().Required())
        projects := terrascale.DefineCollection("projects", terrascale.ModeSchema).
            Field("title", terrascale.Text().Required()).
            Field("owner_id", terrascale.Ref("owners").OnDelete(terrascale.OnDeleteSetNull)).
            Relation("owner", terrascale.RelationSpec{TargetCollection: "owners", LocalField: "owner_id"})

        published, err := tenancy.CreateSchemaTemplate(ctx, terrascale.SchemaTemplateRequest{
            Name:        "workspace",
            Version:     2,
            Collections: []terrascale.CreateCollectionRequest{owners.ToCreateRequest(), projects.ToCreateRequest()},
        })
        if err != nil {
            return err
        }
        current, err := tenancy.GetSchemaTemplate(ctx, published.Name, published.Version)
        if err != nil {
            return err
        }

        directory, err := tenancy.DatabaseDirectory(ctx, &terrascale.DatabaseDirectoryOptions{TenantID: provisioned.Tenant.ID, Limit: terrascale.Int(25)})
        if err != nil {
            return err
        }
        var names []string
        for _, entry := range directory.Items {
            if binding := entry.Database.Tenant; binding != nil && binding.Template == current.Name {
                names = append(names, entry.Database.Name)
            }
        }

        if len(names) == 0 {
            return nil
        }
        plan, err := tenancy.PreviewSchemaRollout(ctx, current.Name, current.Version, names)
        if err != nil {
            return err
        }
        for _, item := range plan.Items {
            if item.State == "blocked" {
                return fmt.Errorf("%s needs review: %v %s", item.Database, item.Changes, item.Error)
            }
        }

        applied, err := tenancy.ApplySchemaRollout(ctx, current.Name, current.Version, names)
        if err != nil {
            return err
        }
        for _, item := range applied.Items {
            fmt.Println(item.Database, item.State, item.Changes)
        }
        """;
}
