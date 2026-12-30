namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string LiveBasic = """
        live, err := posts.Live(ctx, &terrascale.LiveQueryOptions{
            Where: terrascale.Ptr(terrascale.Eq("published", true)),
            Sort:  []terrascale.SortSpec{{Field: "views", Direction: terrascale.Desc}},
            Limit: terrascale.Int(20),
            Total: true,
        }, nil)
        if err != nil {
            return err
        }
        defer live.Close()

        changes, stop := live.Changes()
        defer stop()
        for range changes {
            snap := live.Get()
            if snap.Status == terrascale.LiveStatusError && snap.Err != nil {
                return snap.Err
            }
            rows, err := terrascale.LiveItems[Post](live)
            if err != nil {
                return err
            }
            for _, row := range rows {
                fmt.Println(row.ID, row.Data.Title, row.Data.Views)
            }
            if snap.Total != nil {
                fmt.Println("total", *snap.Total)
            }
        }
        return nil
        """;

    public const string WatchQuery = """
        review := posts.Query().
            WhereEq("status", "review").
            WhereGte("views", 100).
            Sort("updatedAt", terrascale.Desc).
            Include("writer", nil).
            IncludeTotal(true).
            Limit(25)
        live, err := review.Watch(ctx, nil)
        if err != nil {
            return err
        }
        defer live.Close()

        changes, stop := live.Changes()
        defer stop()
        for range changes {
            snap := live.Get()
            if snap.Status == terrascale.LiveStatusError && snap.Err != nil {
                return snap.Err
            }
            rows, err := terrascale.LiveItems[Post](live)
            if err != nil {
                return err
            }
            if snap.Total != nil {
                fmt.Println(len(rows), "of", *snap.Total, "in review")
            }
        }
        return ctx.Err()
        """;

    public const string LiveSession = """
        session := db.Live(&terrascale.LiveSessionOptions{Context: ctx})
        defer session.Close()

        feed, err := session.Query("posts", &terrascale.LiveQueryOptions{
            Where: terrascale.Ptr(terrascale.Eq("published", true)),
            Sort:  []terrascale.SortSpec{terrascale.ParseSort("-createdAt")},
            Limit: terrascale.Int(50),
        })
        if err != nil {
            return err
        }
        doc, err := session.Doc("posts", "welcome", &terrascale.LiveDocOptions{Select: []string{"title", "views"}})
        if err != nil {
            return err
        }
        counts, err := session.Aggregate("posts", terrascale.LiveAggregateOptions{
            GroupBy: []string{"published"},
            Metrics: []terrascale.AggregateMetric{terrascale.Metric("n", terrascale.AggCount, "")},
        })
        if err != nil {
            return err
        }
        hits, err := session.Search("posts", "documents", &terrascale.LiveSearchOptions{Limit: terrascale.Int(10)})
        if err != nil {
            return err
        }

        unsubscribe := feed.Subscribe(func() {
            snap := feed.Get()
            fmt.Println(snap.Status, len(snap.Items), session.Size())
        })
        defer unsubscribe()

        if row, ok := doc.Row("welcome"); ok {
            fmt.Println(row.Data["title"], row.UpdatedAt)
        }
        fmt.Println(counts.Get().AggregateRows, len(hits.Items()))
        <-session.Done()
        """;

    public const string LiveFromQuery = """
        query := posts.Query().WhereEq("status", "review").Sort("updatedAt", terrascale.Desc).Limit(25)
        review, err := posts.LiveFromQuery(ctx, query, &terrascale.LiveSessionOptions{Debounce: 50 * time.Millisecond})
        if err != nil {
            return err
        }
        defer review.Close()
        fmt.Println(review.Name(), review.Kind(), review.Session().Status())
        """;

    public const string LiveMutations = """
        mutate := session.Mutate()

        draft := mutate.Insert(ctx, "posts", terrascale.Document{"title": "Draft", "views": 0}, nil)
        written, err := draft.WaitWritten(ctx)
        if err != nil {
            return err
        }
        fmt.Println(written.Document.ID, draft.Status(), draft.Bookmark())
        if _, err := draft.WaitSettled(ctx); err != nil {
            return err
        }
        if row, ok := feed.Row(written.Document.ID); ok {
            fmt.Println(row.Data["title"])
        }

        bump := mutate.Update(ctx, "posts", "welcome", terrascale.Patch{"views": 11}, &terrascale.LiveUpdateOptions{Unset: []string{"draft_note"}})
        remove := mutate.Delete(ctx, "posts", "old-post")
        for _, m := range []*terrascale.LiveMutation{bump, remove} {
            if _, err := m.WaitSettled(ctx); err != nil {
                fmt.Println(m.Kind(), m.ID(), "failed:", describe(err))
            }
        }
        """;

    public const string LiveCache = """
        cache := terrascale.NewLiveQueryCache(db, &terrascale.LiveCacheOptions{
            LiveSessionOptions:   terrascale.LiveSessionOptions{Context: ctx},
            Grace:                terrascale.DefaultLiveCacheGrace,
            MaxQueriesPerSession: terrascale.DefaultMaxQueriesPerSession,
        })
        defer cache.Close()

        options := &terrascale.LiveQueryOptions{Where: terrascale.Ptr(terrascale.Eq("published", true)), Limit: terrascale.Int(20)}
        first := cache.AcquireQuery("posts", options, "")
        release := first.Retain()
        defer release()

        second := cache.AcquireQuery("posts", options, "")
        fmt.Println(first.Key() == second.Key(), first.Handle() == second.Handle(), cache.Size())

        stopWatching := cache.OnInvalidate("posts", func() { fmt.Println("posts changed") })
        defer stopWatching()

        if _, err := cache.Mutate().Update(ctx, "posts", "welcome", terrascale.Patch{"views": 12}, nil).WaitSettled(ctx); err != nil {
            return err
        }
        cache.InvalidateCollection("posts")
        cache.ResyncAll()
        """;

    public const string Subscribe = """
        sub, err := posts.Subscribe(ctx, &terrascale.SubscribeOptions{
            Events:   []terrascale.ChangeEventType{terrascale.EventInsert, terrascale.EventUpdate},
            AfterSeq: terrascale.Ptr(int64(0)),
        })
        if err != nil {
            return err
        }
        defer sub.Close()

        for event, err := range sub.Events() {
            if err != nil {
                return err
            }
            if event.EventType == terrascale.EventOverflow {
                fmt.Println("overflow:", event.OverflowReason, "resume from", sub.LastEventID())
                break
            }
            if event.Document != nil {
                fmt.Println(event.Seq, event.EventType, event.DocumentID, event.Document.Title)
            }
        }
        return sub.Err()
        """;

    public const string SubscribeLevels = """
        everything, err := db.Subscribe(ctx, nil)
        if err != nil {
            return err
        }
        defer everything.Close()

        typed, err := terrascale.SubscribeDatabase[Post](ctx, db, &terrascale.SubscribeOptions{DocumentID: "welcome"})
        if err != nil {
            return err
        }
        defer typed.Close()

        project, err := session.Projects().Subscribe(ctx, projectID, &terrascale.SubscribeOptions{IdleTimeout: 2 * time.Minute})
        if err != nil {
            return err
        }
        defer project.Close()
        """;

    public const string Files = """
        files := client.Files("")
        if _, err := files.CreateBucket(ctx, "avatars"); err != nil && !terrascale.IsConflict(err) {
            return err
        }
        avatars := files.Bucket("avatars")

        info, err := avatars.PutBytes(ctx, "ada.png", png, &terrascale.PutObjectOptions{ContentType: "image/png"})
        if err != nil {
            return err
        }
        fmt.Println(info.Key, info.SizeBytes, info.SHA256)

        report, err := os.Open("report.csv")
        if err != nil {
            return err
        }
        defer report.Close()
        if _, err := avatars.Put(ctx, "reports/q3.csv", report, &terrascale.PutObjectOptions{ContentType: "text/csv"}); err != nil {
            return err
        }

        obj, err := avatars.Get(ctx, "ada.png", nil)
        if err != nil {
            return err
        }
        defer obj.Close()
        data, err := obj.Bytes()
        if err != nil {
            return err
        }
        fmt.Println(len(data), obj.ContentType, obj.ETag)

        listing, err := avatars.List(ctx, &terrascale.ListObjectsOptions{Prefix: "reports/", Limit: terrascale.Int(100)})
        if err != nil {
            return err
        }
        fmt.Println(len(listing))
        guarded := terrascale.WithRequestOptions(ctx, terrascale.RequestOptions{
            Headers: http.Header{"If-Match": {fmt.Sprintf(`"%s"`, info.SHA256)}},
        })
        if _, err := avatars.Delete(guarded, info.Key); terrascale.ErrorCode(err) == terrascale.CodePreconditionFailed {
            fmt.Println("content changed, kept the current object")
        } else if err != nil {
            return err
        }
        """;

    public const string FilesCaching = """
        _, err := avatars.PutString(ctx, "config.json", `{"theme":"dark"}`, &terrascale.PutObjectOptions{
            ContentType: "application/json",
            IfNoneMatch: "*",
        })
        if terrascale.ErrorCode(err) == terrascale.CodePreconditionFailed {
            fmt.Println("config.json already exists")
        } else if err != nil {
            return err
        }

        head, err := avatars.Head(ctx, "config.json", nil)
        if err != nil {
            return err
        }
        again, err := avatars.Get(ctx, "config.json", &terrascale.GetObjectOptions{IfNoneMatch: head.ETag})
        if err != nil {
            return err
        }
        defer again.Close()
        fmt.Println(again.NotModified, again.Status)

        link, err := avatars.UploadLink(ctx, "users/ada.png", &terrascale.UploadLinkOptions{ContentType: "image/png", MaxBytes: 5_000_000, ExpiresIn: 5 * time.Minute})
        if err != nil {
            return err
        }
        fmt.Println(link.Method, link.ExpiresAt)

        if _, err := avatars.Copy(ctx, "config.json", "config.backup.json", &terrascale.CopyObjectOptions{IfMatch: head.ETag}); err != nil {
            return err
        }

        part, err := avatars.Get(ctx, "video.mp4", &terrascale.GetObjectOptions{Range: terrascale.RangeBetween(0, 1023)})
        if err != nil {
            return err
        }
        defer part.Close()
        first, err := io.ReadAll(part.Body)
        if err != nil {
            return err
        }
        fmt.Println(part.Partial, part.ContentRange, len(first))
        """;

    public const string Backups = """
        backup, err := db.CreateBackup(ctx, "before-migration")
        if err != nil {
            return err
        }
        fmt.Println(backup.ID, backup.Format, backup.ChainDepth, backup.CompressedBytes)

        list, err := db.BackupList(ctx)
        if err != nil {
            return err
        }
        if list.Schedule != nil {
            fmt.Println(len(list.Items), list.Schedule.IntervalHours, list.Schedule.RetentionCount)
        }

        download, err := db.DownloadBackup(ctx, backup.ID)
        if err != nil {
            return err
        }
        defer download.Close()
        out, err := os.Create(backup.ID + ".db.zst")
        if err != nil {
            return err
        }
        defer out.Close()
        if _, err := io.Copy(out, download.Body); err != nil {
            return err
        }

        restored, err := db.RestoreBackup(ctx, backup.ID)
        if err != nil {
            return err
        }
        fmt.Println(restored.RestoredAt)
        if _, err := db.DeleteBackup(ctx, backup.ID); err != nil {
            return err
        }
        """;

    public const string Tiering = """
        status, err := db.GetStorage(ctx)
        if err != nil {
            return err
        }
        fmt.Println(status.Tier, status.TieringEnabled, status.LocalBytes, status.CompressedBytes)

        if status.Tier == terrascale.StorageTierHot {
            evicted, err := db.Evict(ctx)
            if terrascale.ErrorCode(err) == terrascale.CodeTieringDisabled {
                fmt.Println("cold storage is unavailable")
            } else if err != nil {
                return err
            } else {
                fmt.Println(evicted.CompressedBytes)
            }
        }

        warm, err := db.Hydrate(ctx)
        if err != nil {
            return err
        }
        fmt.Println(warm.Tier, warm.Hydrated, warm.RawBytes)
        """;

    public const string Billing = """
        billing := session.Billing()
        plans, err := billing.Plans(ctx)
        if err != nil {
            return err
        }
        for _, p := range plans {
            fmt.Println(p.Slug, p.MonthlyPriceCents, p.Limits.MaxMonthlyRequests)
            if p.PerMillionRequestsCents != nil {
                fmt.Println(p.UsageBilling, *p.PerMillionRequestsCents, "cents per million billable operations")
            }
            if p.PerGiBMonthCents != nil {
                fmt.Println(*p.PerGiBMonthCents, "cents per GiB-month")
            }
        }

        sub, err := billing.Subscription(ctx)
        if err != nil {
            return err
        }
        fmt.Println(sub.PlanSlug, sub.Status, sub.CurrentPeriodEnd)

        const billingURL = "https://terrascale.tech/app/billing"
        var redirectURL string
        if manageExistingSubscription {
            portal, err := billing.Portal(ctx, terrascale.BillingPortalRequest{ReturnURL: billingURL})
            if err != nil {
                return err
            }
            redirectURL = portal.URL
        } else {
            checkout, err := billing.Checkout(ctx, terrascale.CheckoutRequest{
                PlanSlug:   "pro",
                SuccessURL: billingURL + "?checkout=success",
                CancelURL:  billingURL + "?checkout=canceled",
            })
            if err != nil {
                return err
            }
            redirectURL = checkout.URL
        }
        if redirectURL == "" {
            return fmt.Errorf("missing billing redirect URL")
        }

        account, err := billing.GetAccountUsage(ctx)
        if err != nil {
            return err
        }
        usage, err := billing.Usage(ctx, projectID)
        if err != nil {
            return err
        }
        fmt.Println(account.EffectivePlanSlug, usage.StorageBytes, usage.MonthlyRequests, usage.Limits.MaxMonthlyRequests)
        """;

    public const string Analytics = """
        report, err := client.Analytics().GetAnalytics(ctx, "", &terrascale.AnalyticsOptions{
            Range:    terrascale.AnalyticsRange24h,
            Database: "main",
        })
        if err != nil {
            return err
        }
        fmt.Println(report.Range, report.Totals, len(report.Series), len(report.Endpoints))

        summary, err := client.Analytics().GetMetricsSummary(ctx, "", &terrascale.MetricsSummaryOptions{Range: terrascale.AnalyticsRange7d})
        if err != nil {
            return err
        }
        usage, err := client.Billing().Usage(ctx, "")
        if err != nil {
            return err
        }
        fmt.Println(summary, usage.MonthlyRequests)
        """;

    public const string Webhooks = """
        hooks := client.Webhooks("")
        created, err := hooks.Create(ctx, terrascale.CreateWebhookRequest{
            URL:         "https://example.com/hooks/terrascale",
            Events:      []string{"document.created", "document.updated", "document.deleted"},
            Description: terrascale.Ptr("CRM sync"),
            Database:    terrascale.Ptr("main"),
        })
        if err != nil {
            return err
        }
        fmt.Println(created.ID)

        delivery, err := hooks.Test(ctx, created.ID)
        if err != nil {
            return err
        }
        fmt.Println(delivery.Status, delivery.LastStatusCode)

        deliveries, err := hooks.ListDeliveries(ctx, created.ID, &terrascale.ListDeliveriesOptions{Limit: terrascale.Int(20)})
        if err != nil {
            return err
        }
        for _, d := range deliveries {
            if d.Status == "failed" {
                if _, err := hooks.Redeliver(ctx, created.ID, d.ID); err != nil {
                    return err
                }
            }
        }

        rotated, err := hooks.RotateSecret(ctx, created.ID)
        if err != nil {
            return err
        }
        fmt.Println(rotated.PreviousSecretExpiresAt)

        if _, err := hooks.Update(ctx, created.ID, terrascale.UpdateWebhookRequest{Enabled: terrascale.Bool(false)}); err != nil {
            return err
        }
        """;

    public const string VerifyWebhook = """
        func webhookHandler(secret string) http.HandlerFunc {
            return func(w http.ResponseWriter, r *http.Request) {
                body, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 1<<20))
                if err != nil {
                    http.Error(w, "unreadable body", http.StatusBadRequest)
                    return
                }
                verified, err := terrascale.VerifyWebhookSignature(secret, r.Header.Get(terrascale.HeaderSignature), body, nil)
                if err != nil {
                    http.Error(w, terrascale.ErrorCode(err), http.StatusUnauthorized)
                    return
                }
                fmt.Println(verified.Timestamp, r.Header.Get(terrascale.HeaderEvent), r.Header.Get(terrascale.HeaderDelivery))
                w.WriteHeader(http.StatusNoContent)
            }
        }
        """;

    public const string OAuth = """
        discovery, err := client.Discovery().Discovery(ctx)
        if err != nil {
            return err
        }
        fmt.Println(discovery.Region, discovery.Endpoints.OIDCConfiguration)

        oauth := session.OAuthClients()
        app, err := oauth.Create(ctx, projectID, terrascale.CreateOAuthClientRequest{
            Name:         "Dashboard",
            RedirectURIs: []string{"https://app.example.com/callback"},
            Scopes:       terrascale.Ptr("openid profile email offline_access"),
            IsPublic:     terrascale.Bool(false),
        })
        if err != nil {
            return err
        }
        fmt.Println(app.Client.ClientID)

        tokens, err := oauth.ExchangeCode(ctx, terrascale.ExchangeCodeRequest{
            ClientID:     app.Client.ClientID,
            ClientSecret: app.ClientSecret,
            Code:         code,
            RedirectURI:  "https://app.example.com/callback",
            CodeVerifier: verifier,
        })
        if err != nil {
            return err
        }
        me, err := oauth.GetUserInfo(ctx, tokens.AccessToken)
        if err != nil {
            return err
        }
        fmt.Println(me.Sub, tokens.ExpiresIn)

        if tokens.RefreshToken == "" {
            return nil
        }
        refreshed, err := oauth.RefreshToken(ctx, terrascale.RefreshTokenRequest{
            ClientID:     app.Client.ClientID,
            ClientSecret: app.ClientSecret,
            RefreshToken: tokens.RefreshToken,
        })
        if err != nil {
            return err
        }
        fmt.Println(refreshed.ExpiresIn)
        """;

    public const string Bookmarks = """
        created, err := posts.Insert(ctx, Post{Title: "Fresh"})
        if err != nil {
            return err
        }
        bookmark := client.Bookmark()

        frankfurt, err := terrascale.NewClient(terrascale.ClientOptions{
            URL:      "https://fra.terrascale.tech",
            APIKey:   os.Getenv("TS_KEY"),
            Bookmark: bookmark,
        })
        if err != nil {
            return err
        }
        fresh, err := terrascale.CollectionOf[Post](frankfurt.DB("main"), "posts").Get(ctx, created.ID, nil)
        if err != nil {
            return err
        }
        fmt.Println(fresh.Data.Title, frankfurt.CausalBookmark().Reached(bookmark))
        """;
}
