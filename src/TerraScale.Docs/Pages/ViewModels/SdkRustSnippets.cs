using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public static readonly DocsCodeTab[] InstallGroup =
    [
        new("cargo add", "Shell", """
            cargo add terrascale-sdk --git https://github.com/TerraScale/terrascale --tag sdks-v0.1.0
            cargo add tokio --features rt-multi-thread,macros,time
            cargo add serde --features derive
            cargo add serde_json futures-util
            """),
        new("Cargo.toml", "TOML", """
            [dependencies]
            terrascale-sdk = { git = "https://github.com/TerraScale/terrascale", tag = "sdks-v0.1.0" }
            tokio = { version = "1", features = ["rt-multi-thread", "macros", "time"] }
            serde = { version = "1", features = ["derive"] }
            serde_json = "1"
            futures-util = "0.3"
            """),
        new("Checkout", "Shell", """
            cargo add terrascale-sdk --path ../terrascale/sdk/rust
            cargo add tokio --features rt-multi-thread,macros,time
            cargo add serde --features derive
            cargo add serde_json futures-util
            cargo build --release
            """),
    ];

    public const string Connect = """
        use terrascale_sdk::{ClientOptions, SdkResult, TerraScaleClient};

        #[tokio::main]
        async fn main() -> SdkResult<()> {
            let key = std::env::var("TS_KEY").unwrap_or_default();
            let client = TerraScaleClient::new(ClientOptions::new("https://terrascale.tech").api_key(key))?;

            let db = client.db("main");
            let details = db.get(None).await?;
            println!("{} {} {} {}", details.name, details.tier, details.collection_count, db.project_inferred());
            Ok(())
        }
        """;

    public const string ConnectProject = """
        let token = std::env::var("TS_TOKEN").unwrap_or_default();
        let project_id = std::env::var("TS_PROJECT").unwrap_or_default();
        let session = TerraScaleClient::new(ClientOptions::new("https://terrascale.tech").token(token))?;
        let scoped = session.db_for_project(&project_id, "main");
        println!("{:?} {}", scoped.project_id(), scoped.project_inferred());
        """;

    public const string ClientOptions = """
        let options = ClientOptions::new("https://terrascale.tech")
            .api_key(std::env::var("TS_KEY").unwrap_or_default())
            .timeout(Some(Duration::from_secs(10)))
            .forward_bookmarks(true)
            .header("x-app", "billing-worker")?;
        let client = TerraScaleClient::new(options)?;

        let quick = RequestOptions::new().timeout(Duration::from_secs(2)).header("x-trace-id", "checkout-42")?;
        let details = client.db("main").get(Some(&quick)).await?;
        println!("{} {}", client.url(), details.local_bytes);
        """;

    public const string Databases = """
        let databases = client.databases();
        let created = databases.create("analytics", None).await?;
        let all = databases.list(None, None).await?;
        let page = databases.list_page(Some(&PageOptions { limit: Some(50), cursor: None }), None).await?;
        let details = databases.get("main", None).await?;
        println!("{} {} {:?} {}", created.id, all.len(), page.next_cursor, details.local_bytes);
        databases.delete("analytics", None).await?;
        let main = databases.db("main");
        println!("{}", main.name());
        """;

    public const string Tokens = """
        let per_user = client.with_token(Some(user_token))?;
        let me = per_user.auth().me(None).await?;
        println!("{}", me.id);

        client.set_token(None)?;
        """;

    public const string ErrorShape = """
        pub struct SdkError {
            pub kind: ErrorKind,
            pub category: ErrorCategory,
            pub status: Option<u16>,
            pub code: String,
            pub message: String,
            pub request_id: Option<String>,
            pub retry_after_seconds: Option<u64>,
            pub outcome_unknown: bool,
        }

        pub type SdkResult<T> = Result<T, SdkError>;
        """;

    public const string Describe = """
        fn describe(error: &SdkError) -> String {
            match error.category {
                ErrorCategory::Validation => format!("invalid input: {}", error.message),
                ErrorCategory::Unauthorized | ErrorCategory::Forbidden => format!("check your token: {}", error.code),
                ErrorCategory::PlanLimitExceeded => "upgrade your plan".to_owned(),
                ErrorCategory::NotFound => format!("missing: {}", error.code),
                ErrorCategory::Conflict => format!("conflict: {}", error.code),
                ErrorCategory::PayloadTooLarge => "payload too large".to_owned(),
                ErrorCategory::RateLimited | ErrorCategory::ServiceUnavailable => {
                    format!("retry in {}s", error.retry_after_seconds.unwrap_or(1))
                }
                ErrorCategory::Server
                | ErrorCategory::Unexpected
                | ErrorCategory::Network
                | ErrorCategory::Timeout
                | ErrorCategory::Aborted
                | ErrorCategory::Parse
                | ErrorCategory::Invalid => format!(
                    "{} failure (request {})",
                    error.kind.as_str(),
                    error.request_id.as_deref().unwrap_or("n/a")
                ),
            }
        }
        """;

    public const string ErrorHelpers = """
        match posts.insert(&Post { title: "Hello".into(), ..Post::default() }, None).await {
            Ok(created) => println!("created {}", created.id),
            Err(error) if error.code == "unique_violation" => println!("duplicate title"),
            Err(error) if error.category == ErrorCategory::NotFound => println!("collection is missing"),
            Err(error) if error.is_outcome_unknown() => println!("write may have committed; read back before retrying"),
            Err(error) if error.is_retryable() => println!("try again: {}", describe(&error)),
            Err(error) => return Err(error.into()),
        }
        """;

    public const string Retry = """
        async fn with_retry<T, F, Fut>(attempts: u32, mut call: F) -> SdkResult<T>
        where
            F: FnMut() -> Fut,
            Fut: std::future::Future<Output = SdkResult<T>>,
        {
            let mut attempt = 1;
            loop {
                match call().await {
                    Err(error) if error.is_retryable() && attempt < attempts => {
                        let wait = error
                            .retry_after_seconds
                            .map_or(Duration::from_millis(200 * u64::from(attempt)), Duration::from_secs);
                        tokio::time::sleep(wait).await;
                        attempt += 1;
                    }
                    outcome => return outcome,
                }
            }
        }
        """;

    public const string RetryUse = """
        let doc = with_retry(3, || posts.get("welcome", None)).await?;
        println!("{}", doc.data.title);
        """;

    public const string Accounts = """
        let accounts = TerraScaleClient::new(ClientOptions::new("https://terrascale.tech"))?;
        let registered = accounts.auth().register("ada@example.com", "correct-horse-battery", "Ada", true, None).await?;
        println!("{}", registered.user.id);

        let projects = accounts.projects();
        let project = projects.create("blog", None).await?;
        let key = projects.create_key(&project.id, "backend", None).await?;
        println!("{}", key.key.id);

        projects.create_database(&project.id, "main", None).await?;
        """;

    public const string Login = """
        let auth = client.auth();
        let token = match auth.login("ada@example.com", "correct-horse-battery", false, None).await? {
            LoginResponse::Authenticated(session) => session.token,
            LoginResponse::MfaRequired { challenge_token } => {
                auth.complete_mfa_challenge(&challenge_token, "123456", false, None).await?.token
            }
        };
        let session = client.with_token(Some(&token))?;
        println!("{:?}", session.token().is_some());
        """;

    public const string AccountLifecycle = """
        let auth = session.auth();
        auth.update_me("Ada Lovelace", None).await?;
        auth.change_password("correct-horse-battery", "even-longer-passphrase", None).await?;

        for s in auth.list_sessions(None).await? {
            println!("{} {} {} {}", s.id, s.current, s.created_at, s.expires_at);
        }
        """;

    public const string ProjectsKeys = """
        let projects = session.projects();
        projects.update(project_id, "blog_prod", None).await?;

        let reader = projects
            .create_key(
                project_id,
                "analytics-reader",
                Some(&CreateApiKeyOptions {
                    scopes: Some(vec![ApiKeyScope::Read]),
                    expires_at: Some("2027-01-01T00:00:00Z".into()),
                    ..CreateApiKeyOptions::default()
                }),
            )
            .await?;

        let rotated = projects.rotate_key(project_id, &reader.key.id, None).await?;
        println!("{}", rotated.key.id);

        for k in projects.list_keys(project_id, None, None).await? {
            println!("{} {:?} {:?} {:?}", k.name, k.scopes, k.expires_at, k.last_used_at);
        }
        projects.revoke_key(project_id, &reader.key.id, None).await?;
        """;

    public const string Pagination = """
        use futures_util::StreamExt;

        let projects = session.projects();
        let pages = stream_cursor_pages(
            |cursor| {
                let projects = projects.clone();
                async move { projects.list_page(Some(&PageOptions { limit: Some(50), cursor }), None).await }
            },
            None,
        );
        let mut pages = std::pin::pin!(pages);
        while let Some(page) = pages.next().await {
            for p in page?.items {
                println!("{} {} {:?}", p.id, p.name, p.role);
            }
        }
        """;

    public const string Team = """
        let projects = session.projects();
        let invite = projects.invite_member(project_id, "grace@example.com", ProjectRole::Viewer, None).await?;

        let joined = grace.projects().accept_invite(&invite.token, None).await?;
        println!("{}", joined.role);

        let invitee = grace.auth().me(None).await?;
        projects.update_member_role(&joined.project_id, &invitee.id, ProjectRole::Member, None).await?;

        let audit = projects
            .list_audit_logs(
                project_id,
                Some(&ListAuditLogsOptions { limit: Some(20), action: Some("member.invited".into()), ..ListAuditLogsOptions::default() }),
            )
            .await?;
        println!("{} {:?}", audit.items.len(), audit.next_cursor);
        """;

    public const string Schema = """
        fn authors_schema() -> CollectionSchema {
            CollectionSchema::new("authors", CollectionMode::Schema)
                .field("name", FieldSpec::text().required())
                .field("email", FieldSpec::text().required().unique())
        }

        fn posts_schema() -> CollectionSchema {
            CollectionSchema::new("posts", CollectionMode::Hybrid)
                .field("title", FieldSpec::text().required().searchable().length(None, Some(200)))
                .field("views", FieldSpec::whole().default_value("0").range(Some(0.0), None))
                .field("published", FieldSpec::boolean().default_value("false"))
                .field("status", FieldSpec::text().allowed_values(["draft", "review", "live"]))
                .field("author_id", FieldSpec::reference("authors").on_delete(OnDeleteAction::Cascade))
                .relation("writer", RelationSpec::new("authors", "author_id"))
                .index("by_views", ["views"], false)
        }
        """;

    public const string SchemaCreate = """
        match db.create_collection(&authors_schema(), None).await {
            Ok(_) => {}
            Err(error) if error.category == ErrorCategory::Conflict => {}
            Err(error) => return Err(error.into()),
        }
        let posts = db.collection::<Post>("posts");
        let def = posts.create(Some(&posts_schema()), None).await?;
        println!("{} {:?} {} {}", def.name, def.mode, def.fields.len(), def.relations.len());
        """;

    public const string SchemaEvolution = """
        posts.add_field("rating", &FieldSpec::real().range(Some(0.0), Some(5.0)), None).await?;
        posts.add_field("slug", &FieldSpec::text().required().default_value("untitled"), None).await?;
        posts.create_index("by_rating", &["rating", "published"], false, None).await?;
        for ix in posts.list_indexes(None).await? {
            println!("{} {:?} {} {}", ix.name, ix.fields, ix.unique, ix.implicit);
        }
        posts
            .add_relation("comments", &RelationSpec::new("comments", "id").target_field("post_id").many(), None)
            .await?;
        posts.drop_index("by_rating", None).await?;
        posts.drop_field("rating", None).await?;
        let def = posts.describe(None).await?;
        println!("{} {}", def.fields.len(), def.indexes.len());
        """;

    public const string PostType = """
        use serde::{Deserialize, Serialize};

        #[derive(Debug, Clone, Default, Serialize, Deserialize)]
        struct Post {
            title: String,
            #[serde(default)]
            views: i64,
            #[serde(default)]
            published: bool,
            #[serde(default, skip_serializing_if = "Option::is_none")]
            status: Option<String>,
            #[serde(default, skip_serializing_if = "Option::is_none")]
            author_id: Option<String>,
            #[serde(default, skip_serializing_if = "Vec::is_empty")]
            tags: Vec<String>,
        }
        """;

    public const string TypedCrud = """
        let posts = db.collection::<Post>("posts");

        let created = posts.insert(&Post { title: "Hello".into(), views: 1, published: true, ..Post::default() }, None).await?;
        println!("{} {} {}", created.id, created.created_at, created.data.title);

        let options = GetOptions { include: vec!["writer".into()], select: vec!["title".into(), "views".into()], ..GetOptions::default() };
        let got = posts.get(&created.id, Some(&options)).await?;
        println!("{}", got.data.views);

        let updated = posts.update(&created.id, &json!({ "views": 2 }), None).await?;
        println!("{}", updated.updated_at);

        let welcome = posts.upsert("welcome", &Post { title: "Welcome".into(), published: true, ..Post::default() }, None).await?;
        println!("{}", welcome.id);

        let deleted = posts.delete(&created.id, None).await?;
        println!("{}", deleted.deleted);
        """;

    public const string ConditionalWrites = """
        let current = posts.get("welcome", None).await?;
        let guarded = UpdateOptions {
            unset: vec!["draft_note".into()],
            expected_updated_at: Some(current.updated_at.clone()),
            ..UpdateOptions::default()
        };
        match posts.update(&current.id, &json!({ "views": current.data.views + 1 }), Some(&guarded)).await {
            Ok(updated) => println!("now {}", updated.data.views),
            Err(error) if error.code == "precondition_failed" => println!("changed since it was read, re-read and retry"),
            Err(error) => return Err(error.into()),
        }

        let mut patch = serde_json::Map::new();
        patch.insert("status".into(), json!("live"));
        let patch = merge_unset_patch(patch, &["draft_note".to_owned(), "review_owner".to_owned()])?;
        println!("{:?}", patch.get("$unset"));

        let guarded_delete = WriteOptions { expected_updated_at: Some(current.updated_at), ..WriteOptions::default() };
        posts.delete("welcome", Some(&guarded_delete)).await?;
        """;

    public const string Bulk = """
        let inserted = posts
            .bulk_insert(
                &[
                    Post { title: "Intro".into(), tags: vec!["intro".into()], ..Post::default() },
                    Post { title: "Deep dive".into(), views: 3, ..Post::default() },
                ],
                None,
            )
            .await?;
        println!("{} {:?}", inserted.count, inserted.items.first().map(|d| &d.id));

        let updated = posts
            .bulk_update(&Filter::lt("views", 10), &json!({ "published": false, "$unset": ["draft_note"] }), None)
            .await?;
        println!("{} {} {:?}", updated.matched, updated.affected, updated.ids);

        let stale = Filter::and([Filter::eq("published", false), Filter::lt("views", 1)]);
        let removed = posts.bulk_delete(&stale, None).await?;
        println!("{}", removed.affected);
        """;

    public const string Schemaless = """
        let events = db.collection::<Value>("events");
        events.create(None, None).await?;
        let doc = events
            .insert(&json!({ "type": "signup", "meta": { "source": "ads", "campaign": "spring" } }), None)
            .await?;
        println!("{}", doc.data["type"]);

        let recent = events
            .query()
            .where_eq("meta.source", "ads")
            .sort("createdAt", SortDirection::Desc)
            .limit(20)
            .run(None)
            .await?;
        for e in recent.items {
            println!("{} {}", e.id, e.data["type"]);
        }
        """;

    public const string ListCountGet = """
        let options = ListOptions {
            filter: Some(Filter::eq("published", true)),
            sort: vec![SortSpec::parse("-views"), SortSpec::parse("title")],
            include: vec!["writer".into()],
            select: vec!["title".into(), "views".into()],
            limit: Some(20),
            ..ListOptions::default()
        };
        let page = posts.list(Some(&options)).await?;
        println!("{} {} {:?}", page.total, page.items.len(), page.next_cursor);

        let popular = posts.count(Some(&Filter::gte("views", 100)), None).await?;
        println!("{popular}");

        let one = posts.get("welcome", Some(&GetOptions { include: vec!["writer".into()], ..GetOptions::default() })).await?;
        println!("{}", one.data.title);
        """;

    public const string Filters = """
        let popular = Filter::and([
            Filter::eq("published", true),
            Filter::or([Filter::gte("views", 1000), Filter::array_contains("tags", "featured")]),
            Filter::not(Filter::in_list("status", ["draft", "review"])),
            Filter::i_contains("title", "documents"),
            Filter::is_not_null("author_id"),
            Filter::relation("writer", Some(Filter::ends_with("email", "@example.com"))),
        ]);
        let count = posts.count(Some(&popular), None).await?;

        let recent = Filter::gte("createdAt", "2026-01-01T00:00:00Z").and(Filter::exists("meta.featured", true));
        let json = serde_json::to_string(&recent).map_err(|err| SdkError::parse_error(err.to_string()))?;
        println!("{count} {json}");
        """;

    public const string QueryBuilder = """
        let top = posts
            .query()
            .where_eq("published", true)
            .where_gte("views", 100)
            .where_in("status", ["live", "review"])
            .where_is_not_null("author_id")
            .sort("views", SortDirection::Desc)
            .include_relation("writer")
            .select(["title", "views"])
            .first(None)
            .await?;
        match top {
            Some(doc) => println!("{} {}", doc.id, doc.data.title),
            None => println!("no match"),
        }

        let base = posts.query().where_eq("published", true);
        let drafts = base.clone().where_eq("status", "draft");
        println!("{:?} {:?}", base.request().filter, drafts.request().filter);
        """;

    public const string CursorPagination = """
        let mut cursor: Option<String> = None;
        loop {
            let page = posts
                .query()
                .where_eq("published", true)
                .sort("createdAt", SortDirection::Desc)
                .limit(100)
                .include_total(false)
                .cursor(cursor.as_deref())
                .run(None)
                .await?;
            for doc in &page.items {
                println!("{} {}", doc.id, doc.data.title);
            }
            match page.next_cursor {
                Some(next) if !next.is_empty() => cursor = Some(next),
                _ => break,
            }
        }
        """;

    public const string Streaming = """
        use futures_util::StreamExt;

        let query = posts
            .query()
            .where_eq("published", true)
            .sort("createdAt", SortDirection::Asc)
            .limit(200)
            .include_total(false);

        let mut items = std::pin::pin!(query.stream_items(None));
        while let Some(doc) = items.next().await {
            let doc = doc?;
            println!("{} {}", doc.id, doc.data.views);
        }

        let mut pages = std::pin::pin!(query.stream_pages(None));
        let mut seen = 0;
        while let Some(page) = pages.next().await {
            seen += page?.items.len();
            if seen >= 600 {
                break;
            }
        }
        """;

    public const string Relationships = """
        let authors = db.collection::<Value>("authors");
        let top_posts = IncludeSpec {
            alias: Some("top_posts".into()),
            filter: Some(Filter::eq("published", true)),
            sort: Some(vec![SortSpec::desc("views")]),
            limit: Some(5),
            include: Some(vec![IncludeSpec { limit: Some(3), ..IncludeSpec::new("comments") }]),
            ..IncludeSpec::new("posts")
        };
        let with_posts = authors
            .query()
            .where_relation("posts", Some(Filter::gt("views", 1000)))
            .include(top_posts)
            .run(None)
            .await?;
        for a in with_posts.items {
            println!("{} {}", a.data["name"], a.data["top_posts"]);
        }

        let lonely = authors.query().not(Filter::relation("posts", None)).run(None).await?;
        println!("{}", lonely.items.len());
        """;

    public const string Aggregates = """
        let stats = posts
            .aggregate(
                &AggregateRequest {
                    filter: Some(Filter::eq("published", true)),
                    group_by: Some(vec!["author_id".into()]),
                    metrics: Some(vec![
                        AggregateMetric::new("posts", AggregateFunction::Count, None),
                        AggregateMetric::new("total_views", AggregateFunction::Sum, Some("views")),
                        AggregateMetric::new("avg_views", AggregateFunction::Avg, Some("views")),
                    ]),
                },
                None,
            )
            .await?;
        for row in &stats.rows {
            println!("{:?} {:?} {:?}", row.get("author_id"), row.get("posts"), row.get("total_views"));
        }

        let options = SearchOptions {
            filter: Some(Filter::eq("published", true)),
            limit: Some(10),
            select: vec!["title".into()],
            ..SearchOptions::default()
        };
        let hits = posts.search("hybrid documents", Some(&options)).await?;

        let any = SearchOptions { matching: Some(SearchMatch::Any), languages: vec![SearchLanguage::English], limit: Some(1000), ..SearchOptions::default() };
        let ranked = posts.search_ids("hybrid documents", Some(&any)).await?;
        println!("{} ranked ids", ranked.items.len());
        for hit in hits.items {
            println!("{} {}", hit.id, hit.data.title);
        }
        """;

    public const string Transactions = """
        let result = db
            .begin_transaction()
            .create("authors", &json!({ "name": "Ada", "email": "ada@example.com" }), Some("ada"))
            .create("posts", &Post { title: "Notes".into(), author_id: Some("ada".into()), ..Post::default() }, None)
            .update("posts", "welcome", &json!({ "views": 10 }), &["draft_note".to_owned()])
            .upsert("settings", "site", &json!({ "theme": "dark" }))
            .delete("posts", "old-post")
            .commit(None)
            .await?;
        for r in &result.results {
            println!("{:?} {} {}", r.op, r.collection, r.id);
        }

        let cleanup = db.begin_transaction().delete("posts", "draft-1").delete("posts", "draft-2");
        match cleanup.commit(None).await {
            Ok(_) => {}
            Err(error) if error.category == ErrorCategory::NotFound => println!("rolled back: a draft was already gone"),
            Err(error) => return Err(error.into()),
        }
        """;
}
