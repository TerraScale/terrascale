namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string TenantProvisioning = """
        let key = std::env::var("TS_ADMIN_KEY").unwrap_or_default();
        let project = std::env::var("TS_PROJECT").unwrap_or_default();
        let admin = TerraScaleClient::new(ClientOptions::new("https://terrascale.tech").api_key(key))?;
        let tenancy = admin.tenancy(&project);
        let spec = TenantDatabaseSpec::new("main").template("workspace", Some(1));

        tenancy
            .update_settings(
                &TenancySettings {
                    personal_databases: false,
                    types: vec![TenantTypeDefinition {
                        key: "organization".into(),
                        label: "Organization".into(),
                        fields: Some(vec![TenantFieldDefinition { name: "plan".into(), field_type: "text".into(), required: true }]),
                        databases: Some(vec![spec.clone()]),
                    }],
                },
                None,
            )
            .await?;

        let tenant = EnsureTenantRequest::new("organization", &membership.organization_id, &membership.organization_name)
            .attribute("plan", &membership.plan);
        let provisioned = tenancy.provision_tenant_database(&tenant, &spec, None).await?;

        let db = admin.db_for(&provisioned.database);
        let projects = db.collection::<Project>("projects");
        projects.insert(&Project { title: "Launch plan".into() }, None).await?;
        println!("{} {}", provisioned.tenant.id, provisioned.database.name);
        """;

    public const string SchemaRollout = """
        let tenancy = admin.tenancy(&project);

        let owners = CollectionSchema::new("owners", CollectionMode::Schema).field("name", FieldSpec::text().required());
        let projects = CollectionSchema::new("projects", CollectionMode::Schema)
            .field("title", FieldSpec::text().required())
            .field("owner_id", FieldSpec::reference("owners").on_delete(OnDeleteAction::SetNull))
            .relation("owner", RelationSpec::new("owners", "owner_id"));

        let published = tenancy
            .create_schema_template(
                &SchemaTemplateRequest {
                    name: "workspace".into(),
                    version: 2,
                    collections: vec![owners.to_create_request(), projects.to_create_request()],
                },
                None,
            )
            .await?;
        let current = tenancy.get_schema_template(&published.name, published.version, None).await?;

        let query = DatabaseDirectoryOptions { tenant_id: Some(provisioned.tenant.id.clone()), limit: Some(25), ..DatabaseDirectoryOptions::default() };
        let directory = tenancy.database_directory(Some(&query), None).await?;
        let names: Vec<String> = directory
            .items
            .iter()
            .filter(|entry| {
                entry.database.tenant.as_ref().and_then(|binding| binding.template.as_deref()) == Some(current.name.as_str())
            })
            .map(|entry| entry.database.name.clone())
            .collect();

        if names.is_empty() {
            return Ok(());
        }
        let plan = tenancy.preview_schema_rollout(&current.name, current.version, &names, None).await?;
        let blocked: Vec<_> = plan.items.iter().filter(|item| item.state == "blocked").collect();
        if !blocked.is_empty() {
            for item in blocked {
                println!("{} needs review: {:?} {:?}", item.database, item.changes, item.error);
            }
            return Ok(());
        }

        let applied = tenancy.apply_schema_rollout(&current.name, current.version, &names, None).await?;
        for item in &applied.items {
            println!("{} {} {:?}", item.database, item.state, item.changes);
        }
        """;
}
