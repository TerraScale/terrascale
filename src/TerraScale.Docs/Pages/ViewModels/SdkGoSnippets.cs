using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public static readonly DocsCodeTab[] InstallGroup =
    [
        new("go get", "Shell", """
            go get github.com/TerraScale/terrascale/sdk/go@v0.1.0
            """),
        new("Checkout", "Shell", """
            go mod edit -replace github.com/TerraScale/terrascale/sdk/go=../terrascale/sdk/go
            go mod tidy
            CGO_ENABLED=0 go build ./...
            """),
    ];

    public const string Connect = """
        package main

        import (
            "context"
            "fmt"
            "log"
            "os"

            terrascale "github.com/TerraScale/terrascale/sdk/go"
        )

        func main() {
            client, err := terrascale.NewClient(terrascale.ClientOptions{
                URL:    "https://terrascale.tech",
                APIKey: os.Getenv("TS_KEY"),
            })
            if err != nil {
                log.Fatal(err)
            }

            ctx := context.Background()
            db := client.DB("main")
            details, err := db.Get(ctx)
            if err != nil {
                log.Fatal(err)
            }
            fmt.Println(details.Name, details.Tier, details.CollectionCount, db.ProjectInferred())
        }
        """;

    public const string ConnectProject = """
        session, err := terrascale.NewClient(terrascale.ClientOptions{
            URL:   "https://terrascale.tech",
            Token: os.Getenv("TS_TOKEN"),
        })
        if err != nil {
            return err
        }
        scoped := session.DBForProject(os.Getenv("TS_PROJECT"), "main")
        fmt.Println(scoped.ProjectID(), scoped.ProjectInferred())
        """;

    public const string ClientOptions = """
        client, err := terrascale.NewClient(terrascale.ClientOptions{
            URL:              "https://terrascale.tech",
            APIKey:           os.Getenv("TS_KEY"),
            HTTPClient:       &http.Client{Transport: http.DefaultTransport},
            Headers:          http.Header{"X-App": []string{"billing-worker"}},
            Timeout:          10 * time.Second,
            ForwardBookmarks: terrascale.Bool(true),
        })
        if err != nil {
            return err
        }

        quick := terrascale.WithRequestOptions(ctx, terrascale.RequestOptions{
            Timeout: 2 * time.Second,
            Headers: http.Header{"X-Trace-Id": []string{"checkout-42"}},
        })
        details, err := client.DB("main").Get(quick)
        if err != nil {
            return err
        }
        fmt.Println(client.URL(), details.LocalBytes)
        """;

    public const string Databases = """
        created, err := client.Databases().Create(ctx, "analytics")
        if err != nil {
            return err
        }
        all, err := client.Databases().List(ctx, nil)
        if err != nil {
            return err
        }
        page, err := client.Databases().ListPage(ctx, &terrascale.PageOptions{Limit: terrascale.Int(50)})
        if err != nil {
            return err
        }
        details, err := client.Databases().Get(ctx, "main")
        if err != nil {
            return err
        }
        fmt.Println(created.ID, len(all), page.NextCursor, details.LocalBytes)
        if _, err := client.Databases().Delete(ctx, "analytics"); err != nil {
            return err
        }
        main := client.Databases().DB("main")
        fmt.Println(main.Name())
        """;

    public const string Tokens = """
        perUser := client.WithToken(userToken)
        me, err := perUser.Auth().Me(ctx)
        if err != nil {
            return err
        }
        fmt.Println(me.Email, perUser.Token() == userToken)

        tagged := client.WithHeaders(http.Header{"X-Tenant": []string{"acme"}})
        fmt.Println(tagged.URL())

        client.SetToken(os.Getenv("TS_TOKEN"))
        """;

    public const string ErrorShape = """
        type SdkError struct {
            Kind              ErrorKind
            Category          ErrorCategory
            Status            int
            Code              string
            Message           string
            RequestID         string
            RetryAfterSeconds int
            HasRetryAfter     bool
            OutcomeUnknown    bool
            Region            string
            Failover          []string
            Body              []byte
            Cause             error
        }
        """;

    public const string Describe = """
        func describe(err error) string {
            var sdkErr *terrascale.SdkError
            if !errors.As(err, &sdkErr) {
                return err.Error()
            }
            switch sdkErr.Category {
            case terrascale.CategoryValidation:
                return "invalid input: " + sdkErr.Message
            case terrascale.CategoryUnauthorized, terrascale.CategoryForbidden:
                return "check your token: " + sdkErr.Code
            case terrascale.CategoryPlanLimitExceeded:
                return "upgrade your plan"
            case terrascale.CategoryNotFound:
                return "missing: " + sdkErr.Code
            case terrascale.CategoryConflict:
                return "conflict: " + sdkErr.Code
            case terrascale.CategoryPayloadTooLarge:
                return "payload too large"
            case terrascale.CategoryRateLimited, terrascale.CategoryServiceUnavailable:
                return fmt.Sprintf("retry in %ds", max(sdkErr.RetryAfterSeconds, 1))
            default:
                return fmt.Sprintf("%s failure (request %s)", sdkErr.Kind, sdkErr.RequestID)
            }
        }
        """;

    public const string ErrorHelpers = """
        _, err := posts.Insert(ctx, Post{Title: "Hello"})
        sdkErr, _ := terrascale.AsSdkError(err)
        switch {
        case err == nil:
            fmt.Println("created")
        case terrascale.ErrorCode(err) == terrascale.CodeUniqueViolation:
            fmt.Println("duplicate title")
        case terrascale.IsConflict(err):
            fmt.Println("conflict:", describe(err))
        case terrascale.IsNotFound(err):
            fmt.Println("collection is missing")
        case sdkErr != nil && sdkErr.OutcomeUnknown:
            fmt.Println("write may have committed; read back before retrying")
        case terrascale.IsRetryable(err):
            fmt.Println("try again later")
        default:
            return err
        }
        """;

    public const string Retry = """
        func withRetry[T any](ctx context.Context, attempts int, call func(context.Context) (T, error)) (T, error) {
            var zero T
            for attempt := 1; ; attempt++ {
                out, err := call(ctx)
                if err == nil || !terrascale.IsRetryable(err) || attempt == attempts {
                    return out, err
                }
                delay := time.Duration(attempt) * 200 * time.Millisecond
                if sdkErr, ok := terrascale.AsSdkError(err); ok && sdkErr.HasRetryAfter {
                    delay = time.Duration(sdkErr.RetryAfterSeconds) * time.Second
                }
                select {
                case <-ctx.Done():
                    return zero, ctx.Err()
                case <-time.After(delay):
                }
            }
        }
        """;

    public const string RetryUse = """
        doc, err := withRetry(ctx, 3, func(ctx context.Context) (*terrascale.StoredDocument[Post], error) {
            return posts.Get(ctx, "welcome", nil)
        })
        if err != nil {
            return err
        }
        fmt.Println(doc.Data.Title)
        """;

    public const string Accounts = """
        accounts, err := terrascale.NewClient(terrascale.ClientOptions{URL: "https://terrascale.tech"})
        if err != nil {
            return err
        }
        registered, err := accounts.Auth().Register(ctx, terrascale.RegisterRequest{
            Email:    "ada@example.com",
            Password: "correct-horse-battery",
            Name:     "Ada",
        }, &terrascale.SessionOptions{PersistToken: terrascale.Bool(true)})
        if err != nil {
            return err
        }
        fmt.Println(registered.User.ID)

        project, err := accounts.Projects().Create(ctx, "blog")
        if err != nil {
            return err
        }
        key, err := accounts.Projects().CreateKey(ctx, project.ID, "backend", nil)
        if err != nil {
            return err
        }
        fmt.Println(key.Key.ID)

        if _, err := accounts.Projects().CreateDatabase(ctx, project.ID, "main"); err != nil {
            return err
        }
        """;

    public const string Login = """
        login, err := client.Auth().Login(ctx, terrascale.LoginRequest{
            Email:    "ada@example.com",
            Password: "correct-horse-battery",
        }, &terrascale.SessionOptions{PersistToken: terrascale.Bool(false)})
        if err != nil {
            return err
        }
        token := ""
        if login.IsMfaChallenge() {
            done, err := client.Auth().CompleteMfaChallenge(ctx, terrascale.MfaChallengeInput{
                ChallengeToken: login.Challenge.ChallengeToken,
                Code:           "123456",
            }, &terrascale.SessionOptions{PersistToken: terrascale.Bool(false)})
            if err != nil {
                return err
            }
            token = done.Token
        } else {
            token = login.Auth.Token
        }
        session := client.WithToken(token)
        fmt.Println(session.Token() != "")
        """;

    public const string AccountLifecycle = """
        auth := session.Auth()
        if _, err := auth.UpdateMe(ctx, terrascale.UpdateProfileRequest{Name: "Ada Lovelace"}); err != nil {
            return err
        }
        if _, err := auth.ChangePassword(ctx, terrascale.ChangePasswordRequest{
            CurrentPassword: "correct-horse-battery",
            NewPassword:     "even-longer-passphrase",
        }); err != nil {
            return err
        }

        sessions, err := auth.ListSessions(ctx)
        if err != nil {
            return err
        }
        for _, s := range sessions {
            fmt.Println(s.ID, s.Current, s.CreatedAt, s.ExpiresAt)
        }
        """;

    public const string ProjectsKeys = """
        projects := session.Projects()
        if _, err := projects.Update(ctx, projectID, terrascale.UpdateProjectRequest{Name: "blog_prod"}); err != nil {
            return err
        }

        reader, err := projects.CreateKey(ctx, projectID, "analytics-reader", &terrascale.CreateApiKeyOptions{
            Scopes:    []terrascale.ApiKeyScope{terrascale.ApiKeyScopeRead},
            ExpiresAt: time.Now().Add(30 * 24 * time.Hour),
        })
        if err != nil {
            return err
        }

        rotated, err := projects.RotateKey(ctx, projectID, reader.Key.ID)
        if err != nil {
            return err
        }
        fmt.Println(rotated.Key.ID)

        keys, err := projects.ListKeys(ctx, projectID, nil)
        if err != nil {
            return err
        }
        for _, k := range keys {
            fmt.Println(k.Name, k.Scopes, k.ExpiresAt, k.LastUsedAt)
        }
        if _, err := projects.RevokeKey(ctx, projectID, reader.Key.ID); err != nil {
            return err
        }
        """;

    public const string Pagination = """
        fetch := func(ctx context.Context, cursor string) (*terrascale.Page[terrascale.ProjectInfo], error) {
            return session.Projects().ListPage(ctx, &terrascale.PageOptions{Limit: terrascale.Int(50), Cursor: cursor})
        }
        for page, err := range terrascale.StreamCursorPages(ctx, "", fetch) {
            if err != nil {
                return err
            }
            for _, p := range page.Items {
                fmt.Println(p.ID, p.Name, p.Role)
            }
        }
        """;

    public const string Team = """
        projects := session.Projects()
        invite, err := projects.InviteMember(ctx, projectID, "grace@example.com", terrascale.ProjectRoleViewer)
        if err != nil {
            return err
        }

        joined, err := grace.Projects().AcceptInvite(ctx, invite.Token)
        if err != nil {
            return err
        }
        fmt.Println(joined.Role)

        invitee, err := grace.Auth().Me(ctx)
        if err != nil {
            return err
        }
        if _, err := projects.UpdateMemberRole(ctx, joined.ProjectID, invitee.ID, terrascale.ProjectRoleMember); err != nil {
            return err
        }

        audit, err := projects.ListAuditLogs(ctx, projectID, &terrascale.ListAuditLogsOptions{Limit: terrascale.Int(20), Action: "member.invited"})
        if err != nil {
            return err
        }
        fmt.Println(len(audit.Items), audit.NextCursor)
        """;

    public const string Schema = """
        var authorsDef = terrascale.DefineCollection("authors", terrascale.ModeSchema).
            Field("name", terrascale.Text().Required()).
            Field("email", terrascale.Text().Required().Unique())

        var postsDef = terrascale.DefineCollection("posts", terrascale.ModeHybrid).
            Field("title", terrascale.Text().Required().Searchable().MaxLength(200)).
            Field("views", terrascale.Whole().Default("0").Min(0)).
            Field("published", terrascale.BoolField().Default("false")).
            Field("status", terrascale.Text().AllowedValues("draft", "review", "live")).
            Field("author_id", terrascale.Ref("authors").OnDelete(terrascale.OnDeleteCascade)).
            Relation("writer", terrascale.RelationSpec{TargetCollection: "authors", LocalField: "author_id"}).
            Index(terrascale.IndexSpec{Name: "by_views", Fields: []string{"views"}})
        """;

    public const string SchemaCreate = """
        if _, err := db.CreateCollectionDef(ctx, authorsDef); err != nil && !terrascale.IsConflict(err) {
            return err
        }
        posts := terrascale.CollectionFromDef[Post](db, postsDef)
        def, err := posts.Create(ctx)
        if err != nil {
            return err
        }
        fmt.Println(def.Name, def.Mode, len(def.Fields), len(def.Relations))
        """;

    public const string SchemaEvolution = """
        if _, err := posts.AddField(ctx, "rating", terrascale.Real().Min(0).Max(5)); err != nil {
            return err
        }
        if _, err := posts.AddField(ctx, "slug", terrascale.Text().Required().Default("untitled")); err != nil {
            return err
        }
        if _, err := posts.CreateIndex(ctx, "by_rating", []string{"rating", "published"}, false); err != nil {
            return err
        }
        indexes, err := posts.ListIndexes(ctx)
        if err != nil {
            return err
        }
        for _, ix := range indexes {
            fmt.Println(ix.Name, ix.Fields, ix.Unique, ix.Implicit)
        }
        if _, err := posts.AddRelation(ctx, "comments", terrascale.RelationSpec{
            TargetCollection: "comments",
            LocalField:       "id",
            TargetField:      "post_id",
            Many:             terrascale.Bool(true),
        }); err != nil {
            return err
        }
        if _, err := posts.DropIndex(ctx, "by_rating"); err != nil {
            return err
        }
        if _, err := posts.DropField(ctx, "rating"); err != nil {
            return err
        }
        def, err := posts.Describe(ctx)
        if err != nil {
            return err
        }
        fmt.Println(len(def.Fields), len(def.Indexes))
        """;

    public const string PostType = """
        type Post struct {
            Title     string   `json:"title"`
            Views     int      `json:"views"`
            Published bool     `json:"published"`
            Status    string   `json:"status,omitempty"`
            AuthorID  string   `json:"author_id,omitempty"`
            Tags      []string `json:"tags,omitempty"`
        }
        """;

    public const string TypedCrud = """
        posts := terrascale.CollectionOf[Post](db, "posts")

        created, err := posts.Insert(ctx, Post{Title: "Hello", Views: 1, Published: true})
        if err != nil {
            return err
        }
        fmt.Println(created.ID, created.CreatedAt, created.Data.Title)

        got, err := posts.Get(ctx, created.ID, &terrascale.GetOptions{Include: []string{"writer"}, Select: []string{"title", "views"}})
        if err != nil {
            return err
        }
        fmt.Println(got.Data.Views)

        updated, err := posts.Update(ctx, created.ID, terrascale.Patch{"views": 2}, nil)
        if err != nil {
            return err
        }
        fmt.Println(updated.UpdatedAt)

        welcome, err := posts.Upsert(ctx, "welcome", Post{Title: "Welcome", Published: true}, nil)
        if err != nil {
            return err
        }
        fmt.Println(welcome.ID)

        deleted, err := posts.Delete(ctx, created.ID, nil)
        if err != nil {
            return err
        }
        fmt.Println(deleted.Deleted)
        """;

    public const string ConditionalWrites = """
        current, err := posts.Get(ctx, "welcome", nil)
        if err != nil {
            return err
        }
        _, err = posts.Update(ctx, current.ID, terrascale.Patch{"views": current.Data.Views + 1}, &terrascale.UpdateOptions{
            Unset:             []string{"draft_note"},
            ExpectedUpdatedAt: current.UpdatedAt,
        })
        if terrascale.ErrorCode(err) == terrascale.CodePreconditionFailed {
            fmt.Println("changed since it was read, re-read and retry")
        } else if err != nil {
            return err
        }

        patch, err := terrascale.MergeUnsetPatch(terrascale.Patch{"status": "live"}, []string{"draft_note", "review_owner"})
        if err != nil {
            return err
        }
        fmt.Println(patch["$unset"])

        if _, err := posts.Delete(ctx, "welcome", &terrascale.WriteOptions{ExpectedUpdatedAt: terrascale.ExpectedAt(time.Now())}); err != nil && !terrascale.IsConflict(err) {
            return err
        }
        """;

    public const string Bulk = """
        inserted, err := posts.BulkInsert(ctx, []Post{
            {Title: "Intro", Tags: []string{"intro"}},
            {Title: "Deep dive", Views: 3},
        })
        if err != nil {
            return err
        }
        fmt.Println(inserted.Count, inserted.Items[0].ID)

        updated, err := posts.BulkUpdate(ctx, terrascale.Lt("views", 10), terrascale.Patch{
            "published": false,
            "$unset":    []string{"draft_note"},
        })
        if err != nil {
            return err
        }
        fmt.Println(updated.Matched, updated.Affected, updated.IDs)

        removed, err := posts.BulkDelete(ctx, terrascale.And(terrascale.Eq("published", false), terrascale.Lt("views", 1)))
        if err != nil {
            return err
        }
        fmt.Println(removed.Affected)
        """;

    public const string Schemaless = """
        events := db.Collection("events")
        if _, err := events.Create(ctx); err != nil {
            return err
        }
        doc, err := events.Insert(ctx, terrascale.Document{
            "type": "signup",
            "meta": map[string]any{"source": "ads", "campaign": "spring"},
        })
        if err != nil {
            return err
        }
        fmt.Println(doc.Data["type"])

        recent, err := events.Query().
            WhereEq("meta.source", "ads").
            Sort("createdAt", terrascale.Desc).
            Limit(20).
            Run(ctx)
        if err != nil {
            return err
        }
        for _, e := range recent.Items {
            fmt.Println(e.ID, e.Data["type"])
        }
        """;

    public const string ListCountGet = """
        page, err := posts.List(ctx, &terrascale.ListOptions{
            Where:   terrascale.Ptr(terrascale.Eq("published", true)),
            Sort:    []terrascale.SortSpec{terrascale.ParseSort("-views"), terrascale.ParseSort("title")},
            Include: []string{"writer"},
            Select:  []string{"title", "views"},
            Limit:   terrascale.Int(20),
        })
        if err != nil {
            return err
        }
        fmt.Println(page.Total, len(page.Items), page.NextCursor)

        popular, err := posts.Count(ctx, terrascale.Ptr(terrascale.Gte("views", 100)))
        if err != nil {
            return err
        }
        fmt.Println(popular)

        one, err := posts.Get(ctx, "welcome", &terrascale.GetOptions{Include: []string{"writer"}})
        if err != nil {
            return err
        }
        fmt.Println(one.Data.Title)
        """;

    public const string Filters = """
        popular := terrascale.And(
            terrascale.Eq("published", true),
            terrascale.Or(terrascale.Gte("views", 1000), terrascale.ArrayContains("tags", "featured")),
            terrascale.Not(terrascale.InOf("status", []string{"draft", "review"})),
            terrascale.IContains("title", "documents"),
            terrascale.IsNotNull("author_id"),
            terrascale.Relation("writer", terrascale.Ptr(terrascale.EndsWith("email", "@example.com"))),
        )
        count, err := posts.Count(ctx, &popular)
        if err != nil {
            return err
        }

        shorthand, err := terrascale.FilterFromMap(map[string]any{
            "published": true,
            "views":     map[string]any{"$gte": 1000},
            "$or": []any{
                map[string]any{"status": "live"},
                map[string]any{"tags": map[string]any{"$arrayContains": "featured"}},
            },
        })
        if err != nil {
            return err
        }
        fmt.Println(count, shorthand.Op)
        """;

    public const string QueryBuilder = """
        top, err := posts.Query().
            WhereEq("published", true).
            WhereGte("views", 100).
            WhereIn("status", "live", "review").
            WhereIsNotNull("author_id").
            Sort("views", terrascale.Desc).
            Include("writer", nil).
            Select("title", "views").
            First(ctx)
        if err != nil {
            return err
        }
        if top == nil {
            fmt.Println("no match")
            return nil
        }
        fmt.Println(top.ID, top.Data.Title)

        base := posts.Query().WhereEq("published", true)
        drafts := base.WhereEq("status", "draft")
        fmt.Println(base.ToRequest().Where.Op, drafts.ToRequest().Where.Op)
        """;

    public const string CursorPagination = """
        cursor := ""
        for {
            page, err := posts.Query().
                WhereEq("published", true).
                Sort("createdAt", terrascale.Desc).
                Limit(100).
                IncludeTotal(false).
                Cursor(cursor).
                Run(ctx)
            if err != nil {
                return err
            }
            for _, doc := range page.Items {
                fmt.Println(doc.ID, doc.Data.Title)
            }
            if page.NextCursor == "" {
                break
            }
            cursor = page.NextCursor
        }
        """;

    public const string Streaming = """
        query := posts.Query().
            WhereEq("published", true).
            Sort("createdAt", terrascale.Asc).
            Limit(200).
            IncludeTotal(false)

        for doc, err := range query.StreamItems(ctx) {
            if err != nil {
                return err
            }
            fmt.Println(doc.ID, doc.Data.Views)
        }

        pages := 0
        for page, err := range query.StreamPages(ctx) {
            if err != nil {
                return err
            }
            pages++
            if pages == 3 || len(page.Items) == 0 {
                break
            }
        }
        """;

    public const string Relationships = """
        authors := db.Collection("authors")
        withPosts, err := authors.Query().
            WhereRelation("posts", terrascale.Ptr(terrascale.Gt("views", 1000))).
            Include("posts", &terrascale.IncludeOptions{
                As:    "top_posts",
                Where: terrascale.Ptr(terrascale.Eq("published", true)),
                Sort:  []terrascale.SortSpec{{Field: "views", Direction: terrascale.Desc}},
                Limit: terrascale.Int(5),
                Include: []terrascale.IncludeSpec{
                    terrascale.IncludeOf("comments", &terrascale.IncludeOptions{Limit: terrascale.Int(3)}),
                },
            }).
            Run(ctx)
        if err != nil {
            return err
        }
        for _, a := range withPosts.Items {
            fmt.Println(a.Data["name"], a.Data["top_posts"])
        }

        lonely, err := authors.Query().Not(terrascale.Relation("posts", nil)).Run(ctx)
        if err != nil {
            return err
        }
        fmt.Println(len(lonely.Items))
        """;

    public const string Aggregates = """
        stats, err := posts.Aggregate(ctx, terrascale.AggregateRequest{
            Where:   terrascale.Ptr(terrascale.Eq("published", true)),
            GroupBy: []string{"author_id"},
            Metrics: []terrascale.AggregateMetric{
                terrascale.Metric("posts", terrascale.AggCount, ""),
                terrascale.Metric("total_views", terrascale.AggSum, "views"),
                terrascale.Metric("avg_views", terrascale.AggAvg, "views"),
            },
        })
        if err != nil {
            return err
        }
        for _, row := range stats.Rows {
            fmt.Println(row["author_id"], row["posts"], row["total_views"], row["avg_views"])
        }

        hits, err := posts.Search(ctx, "hybrid documents", &terrascale.SearchOptions{
            Where:  terrascale.Ptr(terrascale.Eq("published", true)),
            Limit:  terrascale.Int(10),
            Select: []string{"title"},
        })
        if err != nil {
            return err
        }
        for _, hit := range hits.Items {
            fmt.Println(hit.ID, hit.Data.Title)
        }

        ranked, err := posts.SearchIDs(ctx, "hybrid documents", &terrascale.SearchOptions{
            Match:     terrascale.MatchAny,
            Languages: []terrascale.SearchLanguage{terrascale.LanguageEnglish, terrascale.LanguagePortuguese},
            Limit:     terrascale.Int(1000),
        })
        if err != nil {
            return err
        }
        for _, hit := range ranked.Items {
            fmt.Println(hit.ID, hit.Score)
        }
        """;

    public const string Transactions = """
        result, err := db.Transaction(ctx, func(tx *terrascale.TransactionBuilder) error {
            tx.Create("authors", terrascale.Document{"name": "Ada", "email": "ada@example.com"}, &terrascale.TxCreateOptions{ID: "ada"}).
                Create("posts", Post{Title: "Notes", AuthorID: "ada"}, nil).
                Update("posts", "welcome", terrascale.Patch{"views": 10}, &terrascale.TxUpdateOptions{Unset: []string{"draft_note"}}).
                Upsert("settings", "site", terrascale.Document{"theme": "dark"}).
                Delete("posts", "old-post")
            return tx.ValidationError()
        })
        if err != nil {
            return err
        }
        for _, r := range result.Results {
            fmt.Println(r.Op, r.Collection, r.ID)
        }

        tx := db.BeginTransaction().Delete("posts", "draft-1").Delete("posts", "draft-2")
        if _, err := tx.Commit(ctx); terrascale.IsNotFound(err) {
            fmt.Println("rolled back: a draft was already gone")
        } else if err != nil {
            return err
        }

        guarded := db.BeginTransaction().
            Update("posts", "welcome", terrascale.Patch{"views": 11}, &terrascale.TxUpdateOptions{IfUpdatedAt: post.UpdatedAt}).
            Delete("posts", "old-post", terrascale.TxDeleteOptions{IfExists: true}).
            ReturnDocuments(false)
        saved, err := guarded.Commit(ctx)
        if terrascale.ErrorCode(err) == terrascale.CodePreconditionFailed {
            fmt.Println("welcome changed after it was read: nothing was saved")
        } else if err != nil {
            return err
        } else {
            fmt.Println("new version", saved.Results[0].UpdatedAt)
        }
        """;
}
