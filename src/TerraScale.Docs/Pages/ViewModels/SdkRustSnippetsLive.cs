namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string LiveBasic = """
        let session = db.live(LiveSessionOptions::default());
        let mut feed = session.query::<Post>(
            "posts",
            LiveQueryOptions {
                filter: Some(Filter::eq("published", true)),
                sort: vec![SortSpec::desc("views")],
                limit: Some(20),
                total: true,
                ..LiveQueryOptions::default()
            },
        );

        while let Some(snapshot) = feed.changed().await {
            if snapshot.status == LiveStatus::Error {
                if let Some(error) = &snapshot.error {
                    return Err(error.clone().into());
                }
            }
            for row in snapshot.items() {
                println!("{} {} {}", row.id, row.data.title, row.data.views);
            }
            if let Some(total) = snapshot.total {
                println!("total {total}");
            }
        }
        """;

    public const string WatchQuery = """
        let review = posts
            .query()
            .where_eq("status", "review")
            .where_gte("views", 100)
            .sort("updatedAt", SortDirection::Desc)
            .include_relation("writer")
            .include_total(true)
            .limit(25);
        let mut live = review.watch(LiveSessionOptions::default())?;

        while let Some(snapshot) = live.changed().await {
            if let Some(error) = &snapshot.error {
                return Err(error.clone().into());
            }
            if let Some(total) = snapshot.total {
                println!("{} of {total} in review", snapshot.len());
            }
        }
        """;

    public const string LiveSession = """
        let session = db.live(LiveSessionOptions { debounce: Duration::from_millis(50), ..LiveSessionOptions::default() });

        let feed = session.query::<Post>(
            "posts",
            LiveQueryOptions { filter: Some(Filter::eq("published", true)), limit: Some(50), ..LiveQueryOptions::default() },
        );
        let doc = session.doc::<Post>("posts", "welcome", LiveDocOptions::default());
        let counts = session.aggregate(
            "posts",
            LiveAggregateOptions {
                aggregate: AggregateRequest {
                    group_by: Some(vec!["published".into()]),
                    metrics: Some(vec![AggregateMetric::new("n", AggregateFunction::Count, None)]),
                    ..AggregateRequest::default()
                },
                ..LiveAggregateOptions::default()
            },
        );
        let hits = session.search::<Post>("posts", "documents", LiveSearchOptions { limit: Some(10), ..LiveSearchOptions::default() });

        let mut rx = feed.receiver();
        tokio::spawn(async move {
            while rx.changed().await.is_ok() {
                let snapshot = rx.borrow_and_update().clone();
                println!("{:?} {}", snapshot.status, snapshot.len());
            }
        });

        #[derive(Deserialize)]
        struct PublishedCount {
            published: bool,
            n: i64,
        }
        let snapshot = counts.get();
        let rows: Vec<PublishedCount> = snapshot.aggregates()?;
        for row in &rows {
            println!("{} {}", row.published, row.n);
        }
        println!("{:?} {} {}", doc.get().get("welcome").map(|r| &r.data.title), hits.get().len(), session.size());
        """;

    public const string LiveFromQuery = """
        let session = db.live(LiveSessionOptions::default());
        let review = posts.query().where_eq("status", "review").sort("updatedAt", SortDirection::Desc).limit(25);
        let live = session.own(session.query_from::<Post, Post>("posts", &review, Some("review".into())));
        println!("{} {:?} {:?}", live.name(), live.kind(), live.status());

        let as_json = live.view::<Value>();
        println!("{}", as_json.get().len());
        """;

    public const string Optimistic = """
        let mutate = session.mutate();

        let draft = mutate.insert(
            "posts",
            &Post { title: "Draft".into(), ..Post::default() },
            LiveInsertOptions::default(),
        );
        let written = draft.written().await?;
        println!("{} {:?} {:?}", written.id, draft.status(), draft.bookmark());
        draft.settled().await?;

        let bump: LiveMutation<StoredDocument<Post>> = mutate.update(
            "posts",
            "welcome",
            &json!({ "views": 11 }),
            LiveUpdateOptions { unset: vec!["draft_note".into()], ..LiveUpdateOptions::default() },
        );
        let remove = mutate.delete("posts", "old-post", None);
        if let Err(error) = bump.settled().await {
            println!("{:?} {} failed: {}", bump.kind(), bump.id(), describe(&error));
        }
        remove.settled().await?;
        """;

    public const string LiveCache = """
        let cache = LiveQueryCache::new(
            db.clone(),
            LiveCacheOptions {
                grace: DEFAULT_LIVE_CACHE_GRACE,
                max_queries_per_session: DEFAULT_MAX_QUERIES_PER_SESSION,
                ..LiveCacheOptions::default()
            },
        );

        let options = LiveQueryOptions { filter: Some(Filter::eq("published", true)), limit: Some(20), ..LiveQueryOptions::default() };
        let first = cache.acquire_query::<Post>("posts", &options);
        let guard = first.retain();
        let second = cache.acquire_query::<Post>("posts", &options);
        println!("{} {} {}", first.key() == second.key(), first.query().name(), cache.size());

        let _watch = cache.on_invalidate("posts", || println!("posts changed"));
        let bump: LiveMutation<StoredDocument<Post>> = cache.update("posts", "welcome", &json!({ "views": 12 }), LiveUpdateOptions::default());
        bump.settled().await?;

        cache.invalidate_collection("posts");
        cache.resync_all();
        guard.release();
        cache.close();
        """;

    public const string Subscribe = """
        let mut sub = posts.subscribe(SubscribeOptions {
            events: vec![RealtimeDocumentEvent::Insert, RealtimeDocumentEvent::Update],
            after_seq: Some(0),
            ..SubscribeOptions::default()
        })?;

        while let Some(event) = sub.next().await {
            match event {
                SubscriptionEvent::Change(change) => {
                    println!("{} {} {}", change.seq, change.event_type, change.document_id);
                }
                SubscriptionEvent::Resync { reason } | SubscriptionEvent::Overflow { reason } => {
                    println!("refresh the collection after {reason}");
                    break;
                }
                _ => continue,
            }
        }
        if let Some(error) = sub.error() {
            return Err(error.clone().into());
        }
        """;

    public const string SubscribeLevels = """
        let everything = db.subscribe::<Value>(SubscribeOptions::default())?;
        let one_doc = db.subscribe::<Post>(SubscribeOptions { document_id: Some("welcome".into()), ..SubscribeOptions::default() })?;
        let project = session.projects().subscribe::<Value>(
            project_id,
            SubscribeOptions { idle_timeout: Some(Duration::from_secs(120)), ..SubscribeOptions::default() },
        )?;

        let mut stream = std::pin::pin!(everything.into_stream());
        while let Some(event) = stream.next().await {
            println!("{} {} {}", event.collection, event.event_type, event.document_id);
        }
        println!("{} {}", one_doc.is_closed(), project.is_closed());
        """;

    public const string Files = """
        let files = client.files(None);
        match files.create_bucket("avatars", None).await {
            Ok(_) => {}
            Err(error) if error.category == ErrorCategory::Conflict => {}
            Err(error) => return Err(error.into()),
        }

        let png_options = PutObjectOptions { content_type: Some("image/png".into()), ..PutObjectOptions::default() };
        let info = files.put("avatars", "ada.png", png.to_vec(), Some(&png_options)).await?;
        println!("{} {} {}", info.key, info.size_bytes, info.sha256);

        let csv_options = PutObjectOptions { content_type: Some("text/csv".into()), ..PutObjectOptions::default() };
        files.put("avatars", "reports/q3.csv", std::fs::read("report.csv")?, Some(&csv_options)).await?;

        let mut object = files.get("avatars", "ada.png", None).await?;
        let bytes = object.bytes().await?;
        println!("{} {} {:?}", bytes.len(), object.content_type, object.etag);

        let listing = files
            .list_objects("avatars", Some(&ListObjectsOptions { prefix: Some("reports/".into()), limit: Some(100), ..ListObjectsOptions::default() }))
            .await?;
        println!("{}", listing.len());
        let mut guarded = RequestOptions::default();
        guarded.headers.insert("if-match", format!("\"{}\"", info.sha256).parse()?);
        match files.delete("avatars", &info.key, Some(&guarded)).await {
            Ok(_) => {}
            Err(error) if error.code == "precondition_failed" => println!("content changed, kept the current object"),
            Err(error) => return Err(error.into()),
        }
        """;

    public const string FilesCaching = """
        let create_only = PutObjectOptions {
            content_type: Some("application/json".into()),
            if_none_match_any: true,
            ..PutObjectOptions::default()
        };
        match files.put("avatars", "config.json", r#"{"theme":"dark"}"#, Some(&create_only)).await {
            Ok(_) => {}
            Err(error) if error.code == "precondition_failed" => println!("config.json already exists"),
            Err(error) => return Err(error.into()),
        }

        let head = files.head("avatars", "config.json", None, None).await?;
        let cached = GetObjectOptions { if_none_match: head.etag.clone(), ..GetObjectOptions::default() };
        let again = files.get("avatars", "config.json", Some(&cached)).await?;
        println!("{} {}", again.not_modified, again.status);

        let limits = UploadLinkOptions { content_type: Some("image/png".into()), max_bytes: Some(5_000_000), ..UploadLinkOptions::default() };
        let link = files.upload_link("avatars", "users/ada.png", &limits, None).await?;
        println!("{} {}", link.method, link.expires_at);
        files.copy("avatars", "config.json", "config.backup.json", None).await?;

        let ranged = GetObjectOptions {
            range: Some(ByteRange::From { start: 0, end: Some(1023) }),
            disposition: Some(Disposition::Attachment),
            ..GetObjectOptions::default()
        };
        let mut part = files.get("avatars", "video.mp4", Some(&ranged)).await?;
        let first = part.bytes().await?;
        println!("{} {:?} {}", part.partial, part.content_range, first.len());
        """;

    public const string Backups = """
        let backup = db.create_backup(Some("before-migration"), None).await?;
        println!("{} {} {} {}", backup.id, backup.format, backup.chain_depth, backup.compressed_bytes);

        let list = db.backup_list(None).await?;
        if let Some(schedule) = &list.schedule {
            println!("{} {} {}", list.items.len(), schedule.interval_hours, schedule.retention_count);
        }

        let mut download = db.download_backup(&backup.id, None).await?;
        let bytes = download.object.bytes().await?;
        let name = download.file_name.clone().unwrap_or_else(|| format!("{}.db.zst", backup.id));
        std::fs::write(&name, &bytes)?;
        println!("{name} {:?}", download.sha256);

        let restored = db.restore_backup(&backup.id, None).await?;
        println!("{}", restored.restored_at);
        db.delete_backup(&backup.id, None).await?;
        """;

    public const string Tiering = """
        let status = db.get_storage(None).await?;
        println!("{} {} {} {}", status.tier, status.tiering_enabled, status.local_bytes, status.compressed_bytes);

        if status.tier == "hot" {
            match db.evict(None).await {
                Ok(evicted) => println!("{}", evicted.compressed_bytes),
                Err(error) if error.code == "tiering_disabled" => println!("cold storage is unavailable"),
                Err(error) => return Err(error.into()),
            }
        }

        let warm = db.hydrate(None).await?;
        println!("{} {} {}", warm.tier, warm.hydrated, warm.raw_bytes);
        """;

    public const string Billing = """
        let billing = session.billing();
        for plan in billing.plans(None).await? {
            println!("{} {} {}", plan.slug, plan.monthly_price_cents, plan.limits.max_monthly_requests);
            if let Some(rate) = plan.per_million_requests_cents {
                println!("{:?} {rate} cents per million billable operations", plan.usage_billing);
            }
            if let Some(rate) = plan.per_gib_month_cents {
                println!("{rate} cents per GiB-month");
            }
        }

        let subscription = billing.subscription(None).await?;
        println!("{} {} {:?}", subscription.plan_slug, subscription.status, subscription.current_period_end);

        let billing_url = "https://terrascale.tech/app/billing";
        let redirect_url = if manage_existing_subscription {
            billing.portal(billing_url, None).await?.url
        } else {
            billing.checkout("pro", "https://terrascale.tech/app/billing?checkout=success", billing_url, None).await?.url
        };

        let account = billing.account_usage(None).await?;
        let usage = billing.usage(Some(project_id), None).await?;
        println!("{} {} {} {}", account.effective_plan_slug, usage.storage_bytes, usage.monthly_requests, usage.limits.max_monthly_requests);
        """;

    public const string Analytics = """
        let analytics = client.analytics();
        let report = analytics.get(None, Some(AnalyticsRange::Day), Some("main"), None).await?;
        println!("{} {} {}", report.range, report.series.len(), report.endpoints.len());

        let summary = analytics.metrics_summary(None, Some(AnalyticsRange::Week), None).await?;
        let usage = client.billing().usage(None, None).await?;
        println!("{} {} {} {}", summary.requests, summary.error_rate, summary.p95_ms, usage.monthly_requests);
        """;

    public const string Webhooks = """
        let hooks = client.webhooks(None);
        let created = hooks
            .create(
                &CreateWebhookRequest {
                    url: "https://example.com/hooks/terrascale".into(),
                    events: vec!["document.created".into(), "document.updated".into(), "document.deleted".into()],
                    description: Some("CRM sync".into()),
                    enabled: None,
                    database: Some("main".into()),
                },
                None,
            )
            .await?;
        println!("{}", created.id);

        let delivery = hooks.test(&created.id, None).await?;
        println!("{} {:?}", delivery.status, delivery.last_status_code);

        let recent = ListDeliveriesOptions { limit: Some(20), ..ListDeliveriesOptions::default() };
        for d in hooks.list_deliveries(&created.id, Some(&recent)).await? {
            if d.status == "failed" {
                hooks.redeliver(&created.id, &d.id, None).await?;
            }
        }

        let rotated = hooks.rotate_secret(&created.id, None).await?;
        println!("{}", rotated.previous_secret_expires_at);

        hooks.update(&created.id, &UpdateWebhookRequest { enabled: Some(false), ..UpdateWebhookRequest::default() }, None).await?;
        """;

    public const string VerifyWebhook = """
        fn accept_webhook(secret: &str, signature: Option<&str>, raw_body: &[u8]) -> SdkResult<u64> {
            let verified = verify_webhook_signature(secret, signature, raw_body, VerifyWebhookOptions::default())?;
            Ok(verified.timestamp)
        }
        """;

    public const string VerifyWebhookUse = """
        let signature = headers.get(WEBHOOK_SIGNATURE_HEADER).and_then(|v| v.to_str().ok());
        match accept_webhook(secret, signature, body) {
            Ok(timestamp) => println!("signed at {timestamp}"),
            Err(error) => println!("reject with 401: {}", error.code),
        }
        """;

    public const string OAuth = """
        let discovery = client.discovery().discovery(None).await?;
        println!("{} {:?}", discovery.region, discovery.endpoints.get("oidcConfiguration"));

        let oauth = session.oauth_clients();
        let app = oauth
            .create(
                project_id,
                &CreateOAuthClientRequest {
                    name: "Dashboard".into(),
                    redirect_uris: vec!["https://app.example.com/callback".into()],
                    scopes: Some("openid profile email offline_access".into()),
                    is_public: Some(false),
                },
                None,
            )
            .await?;
        let client_id = app.client.client_id.as_str();
        let secret = app.client_secret.as_deref();

        let tokens = oauth
            .exchange_code(code, "https://app.example.com/callback", verifier, client_id, secret, None)
            .await?;
        let me = oauth.user_info(Some(&tokens.access_token), None).await?;
        println!("{} {}", me.sub, tokens.expires_in);

        if let Some(refresh) = tokens.refresh_token.as_deref() {
            let refreshed = oauth.refresh_token(refresh, None, client_id, secret, None).await?;
            oauth.revoke_token(&refreshed.access_token, Some("access_token"), client_id, secret, None).await?;
        }
        """;

    public const string Bookmarks = """
        let created = posts.insert(&Post { title: "Fresh".into(), ..Post::default() }, None).await?;
        let Some(bookmark) = client.bookmark() else {
            return Ok(());
        };

        let frankfurt = TerraScaleClient::new(
            ClientOptions::new("https://fra.terrascale.tech")
                .api_key(std::env::var("TS_KEY").unwrap_or_default())
                .bookmark(bookmark.as_ref()),
        )?;
        let fresh = frankfurt.db("main").collection::<Post>("posts").get(&created.id, None).await?;
        println!("{}", fresh.data.title);
        """;
}
