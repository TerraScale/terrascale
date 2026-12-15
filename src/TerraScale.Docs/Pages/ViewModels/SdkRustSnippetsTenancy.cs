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

    public const string PersonalDatabase = """
        match tenancy.personal_db("notes", &session.user_id, None, None).await {
            Ok((personal, info)) => {
                let notes = personal.collection::<Note>("notes");
                notes.insert(&Note { title: "First note".into() }, None).await?;
                println!("{}", info.name);
            }
            Err(error) if error.code == PERSONAL_DATABASE_PENDING => {
                let retry = error.retry_after_seconds.unwrap_or(5);
                return Ok(setting_up(retry));
            }
            Err(error) if error.code == PERSONAL_DATABASES_DISABLED || error.code == PERSONAL_DATABASE_BLOCKED => {
                return Ok(unavailable(&error.message));
            }
            Err(error) => return Err(error.into()),
        }
        """;

    public const string ProvisioningIssues = """
        let issues = tenancy.list_provisioning_issues(Some(&PageOptions { limit: Some(50), cursor: None }), None).await?;
        for issue in &issues.items {
            println!("{}: {} after {} attempts, next {}", issue.display_name, issue.reason, issue.attempts, issue.next_attempt_at);
            if let Err(error) = tenancy.retry_provisioning(&issue.id, None).await {
                println!("{}", error.code);
            }
        }
        """;

    public const string RolloutJobs = """
        let selector = SchemaRolloutJobRequest::new("workspace", 2)
            .environment("production")
            .from_version(1);
        let preview = tenancy.create_schema_rollout_job(&selector, None).await?;
        println!("preview {} {}", preview.id, preview.state);

        let jobs = tenancy.list_schema_rollout_jobs(Some(&PageOptions { limit: Some(20), cursor: None }), None).await?;
        for job in &jobs.items {
            println!(
                "{} {}: {} applied, {} pending, {} blocked, {} failed of {}",
                job.id, job.state, job.applied, job.pending, job.blocked, job.failed, job.processed
            );
        }

        let rollout = tenancy.create_schema_rollout_job(&selector.preview(false), None).await?;
        tenancy.pause_schema_rollout_job(&rollout.id, None).await?;
        tenancy.resume_schema_rollout_job(&rollout.id, None).await?;
        """;

    public const string DirectoryAcrossTenants = """
        let query = DatabaseDirectoryOptions {
            search: Some("main".into()),
            limit: Some(50),
            across_tenants: true,
            template: Some("workspace".into()),
            version: Some(1),
            ..DatabaseDirectoryOptions::default()
        };
        let outdated = tenancy.database_directory(Some(&query), None).await?;
        for entry in &outdated.items {
            println!("{:?} {:?} {} {:?}", entry.tenant_display_name, entry.tenant_type, entry.database.name, entry.storage_state);
        }

        let names: Vec<String> = outdated.items.iter().take(MAX_RESOLVE_DATABASES).map(|entry| entry.database.name.clone()).collect();
        let pinned = tenancy.resolve_databases(&names, None).await?;
        """;
}
