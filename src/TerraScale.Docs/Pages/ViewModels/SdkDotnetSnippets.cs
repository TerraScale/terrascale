namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string S01 = """
        git clone https://github.com/TerraScale/terrascale.git
        dotnet pack terrascale/sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -o terrascale-packages
        dotnet add package TerraScale.Sdk --version 0.1.0 --source terrascale-packages
        """;

    public const string S02 = """
        <ItemGroup>
          <ProjectReference Include="sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj" />
          <ProjectReference Include="sdk/dotnet/TerraScale.Sdk.Generators/TerraScale.Sdk.Generators.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
        </ItemGroup>
        """;

    public const string S03 = """
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(
            new Uri("https://terrascale.tech"),
            Environment.GetEnvironmentVariable("TS_KEY"));

        var projectId = Environment.GetEnvironmentVariable("TS_PROJECT")!;
        var db = client.Database(projectId, "main");
        """;

    public const string S04 = """
        using var tuned = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri("https://terrascale.tech"),
            Token = Environment.GetEnvironmentVariable("TS_KEY"),
            Timeout = TimeSpan.FromSeconds(30),
            ForwardBookmarks = true,
        });
        """;

    public const string S05 = """
        var created = await db.CreateCollectionAsync("notes", CollectionMode.Schemaless);

        Console.WriteLine(created switch
        {
            CollectionDefinition definition => $"{definition.Name} ({definition.Mode})",
            ApiFailure failure => $"{failure.StatusCode} {failure.Code}: {failure.Message} [{failure.RequestId}]",
        });
        """;

    public const string S06 = """
        public static class FailureText
        {
            public static string Describe(ApiFailure failure) => failure switch
            {
                ValidationFailed v => $"invalid input: {v.Message}",
                Unauthorized => "sign in again",
                PlanLimitExceeded p => $"upgrade your plan: {p.Message}",
                Forbidden => "this key cannot reach that project",
                NotFound n => $"missing: {n.Code}",
                Conflict c => $"conflict: {c.Code}",
                PayloadTooLarge => "payload too large",
                RateLimited r => $"retry in {r.RetryAfterSeconds ?? 1}s",
                ServiceUnavailable s => $"unavailable, retry in {s.RetryAfterSeconds ?? 1}s",
                ServerFailure s => $"server error {s.StatusCode} (request {s.RequestId})",
                UnexpectedResponse u => $"unexpected {u.StatusCode}: {u.Code}",
                TransportFailure t => $"network: {t.Message}",
                RequestTimedOut t => $"timeout: {t.Message}",
            };
        }
        """;

    public const string S07 = """
        ApiFailure { Code: ApiErrorCodes.ForeignKeyViolation } failure => $"rolled back: {failure.Message}",
        """;

    public const string S08 = """
        var registered = await client.Auth.RegisterAsync("ada@example.com", "correct-horse-battery", "Ada");
        var sessionToken = registered switch
        {
            AuthResponse auth => auth.Token,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        using var session = client.WithToken(sessionToken);

        var newProjectId = await session.Projects.CreateAsync("blog") switch
        {
            ProjectInfo created => created.Id,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        Console.WriteLine(await session.Projects.CreateApiKeyAsync(newProjectId, "backend") switch
        {
            CreatedApiKeyResponse created => created.Secret,
            ApiFailure failure => failure.Message,
        });

        await session.Projects.CreateDatabaseAsync(newProjectId, "main");
        """;

    public const string S09 = """
        await client.Auth.LoginAsync("ada@example.com", "correct-horse-battery", persistToken: true);
        """;

    public const string S10 = """
        await session.Auth.UpdateMeAsync("Ada Lovelace");
        await session.Auth.ChangePasswordAsync("correct-horse-battery", "even-longer-passphrase");

        if (await session.Auth.ListSessionsAsync() is IReadOnlyList<AccountSession> sessions)
        {
            foreach (var s in sessions.Where(s => !s.Current))
            {
                await session.Auth.RevokeSessionAsync(s.Id);
            }
        }

        await session.Auth.LogoutAllAsync();

        var github = client.Auth.SocialStartUrl(SocialProviders.GitHub, next: "/dashboard");
        """;

    public const string S11 = """
        await session.Projects.UpdateProjectAsync(newProjectId, "blog-prod");
        await session.Projects.GetProjectAsync(newProjectId);

        var reader = await session.Projects.CreateApiKeyAsync(
            newProjectId,
            "analytics-reader",
            [ApiKeyScopes.Read],
            expiresAt: DateTimeOffset.Parse("2027-01-01T00:00:00Z"));

        if (reader is CreatedApiKeyResponse readerKey)
        {
            await session.Projects.RotateApiKeyAsync(newProjectId, readerKey.Key.Id);
        }

        await session.Projects.GetDatabaseAsync(newProjectId, "main");
        """;

    public const string S12 = """
        string? cursor = null;
        do
        {
            var page = Unwrap(await session.Projects.ListAsync(new PageOptions(Limit: 50, Cursor: cursor)));
            foreach (var project in page.Items)
            {
                Console.WriteLine(project.Name);
            }
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        static ItemPage<ProjectInfo> Unwrap(ListPageOutcome<ProjectInfo> outcome) => outcome switch
        {
            ItemPage<ProjectInfo> items => items,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        """;

    public const string S13 = """
        var authorsSchema = new CollectionSchemaBuilder()
            .StrictSchema()
            .Text("name", required: true, minLength: 1, maxLength: 120)
            .Text("email", required: true, unique: true)
            .Text("tier", allowedValues: ["free", "pro", "scale"]);

        var postsSchema = new CollectionSchemaBuilder()
            .Hybrid()
            .Text("title", required: true, maxLength: 200)
            .Whole("views", defaultValue: "0", min: 0)
            .Real("rating", min: 0, max: 5)
            .Bool("published")
            .Ref("author_id", "authors", OnDeleteAction.Cascade, required: true)
            .Index("by_author_views", "author_id", "views");

        await db.CreateCollectionAsync("authors", authorsSchema);
        await db.CreateCollectionAsync("posts", postsSchema);
        """;

    public const string S14 = """
        await db.AddFieldAsync("posts", CollectionSchemaBuilder.DefineField("category", FieldType.Text, f => f.Searchable().MaxLength(40)));
        """;

    public const string S15 = """
        await db.DropFieldAsync("posts", "category");
        await db.DropRelationAsync("posts", "writer");

        if (await db.ListIndexesAsync("authors") is IReadOnlyList<IndexInfo> indexes)
        {
            foreach (var index in indexes)
            {
                Console.WriteLine($"{index.Name} [{string.Join(", ", index.Fields)}] unique={index.Unique} implicit={index.Implicit}");
            }
        }

        Console.WriteLine(await db.GetDetailsAsync() switch
        {
            DatabaseDetails details => $"{details.CollectionCount} collections, {details.Tier}, epoch {details.RestoreEpoch}",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string S16 = """
        using System.Text.Json.Serialization;
        using TerraScale.Sdk;

        [TerraScaleCollection("authors")]
        public sealed record Author(string Name, string Email, string? Tier = null);

        [TerraScaleCollection("posts")]
        public sealed record Post(
            string Title,
            [property: JsonPropertyName("author_id")] string AuthorId,
            bool Published = false,
            long Views = 0);
        """;

    public const string S17 = """
        using System.Text.Json.Nodes;

        var authors = db.Collection<Author>();
        var posts = db.Collection<Post>();

        var inserted = await authors.InsertAsync(new Author("Ada", "ada@example.com", "pro"));
        var adaId = inserted switch
        {
            TypedDocument<Author> document => document.Id,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        var post = await posts.InsertAsync(new Post("Hello TerraScale", adaId, Published: true));
        var postId = post switch
        {
            TypedDocument<Post> document => document.Id,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        await posts.UpdateAsync(postId, new JsonObject { ["views"] = 42 });
        await posts.UpsertAsync("welcome", new Post("Welcome", adaId));
        await posts.DeleteAsync("welcome");
        """;

    public const string S18 = """
        <PropertyGroup>
          <TargetFramework>net11.0</TargetFramework>
          <PublishAot>true</PublishAot>
        </PropertyGroup>
        """;

    public const string S19 = """
        dotnet publish -c Release -r linux-x64
        """;

    public const string S20 = """
        using TerraScale.Sdk;

        [TerraScaleDocument]
        public sealed record AuditEntry(string Actor, string Action, DateTimeOffset At);

        public sealed class Repository<T>(DatabaseClient db, string collection)
        {
            private readonly CollectionClient<T> _documents = db.Collection<T>(collection);

            public Task<InsertTypedDocumentOutcome<T>> AddAsync(T document, CancellationToken cancellationToken = default) =>
                _documents.InsertAsync(document, cancellationToken);
        }
        """;

    public const string S21 = """
        var audit = new Repository<AuditEntry>(db, "audit");
        await audit.AddAsync(new AuditEntry("ada", "login", TimeProvider.System.GetUtcNow()));
        """;

    public const string S22 = """
        using System.Text.Json.Serialization;
        using TerraScale.Sdk;

        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
        [JsonDerivedType(typeof(Circle), "circle")]
        [JsonDerivedType(typeof(Square), "square")]
        public abstract record Shape;

        public sealed record Circle(double Radius) : Shape;

        public sealed record Square(double Side) : Shape;

        [JsonSourceGenerationOptions(
            PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonSerializable(typeof(Shape))]
        public sealed partial class AppJsonContext : JsonSerializerContext;
        """;

    public const string S23 = """
        using var shapesClient = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri("https://terrascale.tech"),
            Token = Environment.GetEnvironmentVariable("TS_KEY"),
            TypeInfoResolver = AppJsonContext.Default,
        });

        var shapes = shapesClient.Database(projectId, "main").Collection("shapes", AppJsonContext.Default.Shape);
        await shapes.InsertAsync(new Circle(2.5));
        """;

    public const string S24 = """
        using var dynamicClient = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri("https://terrascale.tech"),
            Token = Environment.GetEnvironmentVariable("TS_KEY"),
            TypeInfoResolver = SdkJson.CreateReflectionResolver(),
        });
        """;

    public const string S25 = """
        if (await posts.GetAsync(postId) is TypedDocument<Post> current)
        {
            var saved = await posts.UpdateAsync(
                postId,
                new JsonObject { ["views"] = current.Data.Views + 1 },
                new UpdateOptions { ExpectedUpdatedAt = current.UpdatedAt, Unset = ["rating"] });

            Console.WriteLine(saved switch
            {
                TypedDocument<Post> updated => $"saved at {updated.UpdatedAt}",
                ApiFailure { Code: ApiErrorCodes.PreconditionFailed } => "changed by someone else, reload and retry",
                ApiFailure failure => failure.Code,
            });
        }

        await db.Collection("events").UnsetFieldsAsync("01JFEVT...", ["meta"]);
        """;

    public const string S26 = """
        Console.WriteLine(await posts.BulkUpdateAsync(Filter.Lt("views", 10), new JsonObject { ["published"] = false }) switch
        {
            BulkWriteResponse bulk => $"{bulk.Affected} of {bulk.Matched} updated",
            ApiFailure failure => failure.Code,
        });

        await posts.BulkDeleteAsync(Filter.And(Filter.Eq("published", false), Filter.Lt("views", 1)));
        """;

    public const string S27 = """
        var events = db.Collection("events");
        await events.CreateCollectionAsync(CollectionMode.Schemaless);
        await events.InsertAsync(new JsonObject
        {
            ["type"] = "signup",
            ["meta"] = new JsonObject { ["source"] = "web" },
        });
        await events.CreateIndexAsync("by_source", ["meta.source"]);
        """;

    public const string S28 = """
        var page = await posts.Query()
            .Where(Filter.And(Filter.Eq("published", true), Filter.Gte("views", 10)))
            .Not(Filter.Contains("title", "draft"))
            .Include("author")
            .SortByDesc("views")
            .Limit(20)
            .RunAsync();

        var lines = page switch
        {
            TypedQueryPage<Post> result => result.Items.Select(item => $"{item.Data.Title} {item.Data.Views} {item.RawData["author"]}").ToList(),
            ApiFailure failure => [failure.Message],
        };
        foreach (var line in lines)
        {
            Console.WriteLine(line);
        }
        """;

    public const string S29 = """
        var unrated = Filter.IsNull("rating");
        var channels = Filter.In("meta.channel", "web", "mobile");
        var notSpam = Filter.NotIn("author_id", "spam-bot", "test-user");
        var intro = Filter.ArrayContains("tags", "intro");
        var rated = Filter.Exists("rating");
        var titled = Filter.IContains("title", "terrascale");
        var since = Filter.Gte("createdAt", TimeProvider.System.GetUtcNow().AddDays(-7));
        """;

    public const string S30 = """
        var popular = await posts.Query()
            .WhereEq("published", true)
            .WhereGt("views", 1000)
            .WhereIn("author_id", "ada", "grace")
            .SortByDesc("views")
            .Limit(10)
            .RunAsync();
        """;

    public const string S31 = """
        string? next = null;
        do
        {
            var pageOfPosts = Unwrap(await posts.Query()
                .SortByDesc("createdAt")
                .Limit(100)
                .IncludeTotal(false)
                .After(next)
                .RunAsync());

            next = pageOfPosts.NextCursor;
        }
        while (next is not null);

        static TypedQueryPage<Post> Unwrap(QueryTypedDocumentsOutcome<Post> outcome) => outcome switch
        {
            TypedQueryPage<Post> page => page,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        """;

    public const string S32 = """
        await foreach (var outcome in posts.Query().WhereEq("published", true).SortByDesc("createdAt").Limit(100).StreamPagesAsync())
        {
            Console.WriteLine(Describe(outcome));
        }

        static string Describe(QueryTypedDocumentsOutcome<Post> outcome) => outcome switch
        {
            TypedQueryPage<Post> page => $"{page.Items.Count} posts, more: {page.NextCursor is not null}",
            ApiFailure failure => $"stopped: {failure.Code}",
        };
        """;

    public const string S33 = """
        await db.AddRelationAsync("posts", "writer", "authors", "author_id");
        """;

    public const string S34 = """
        await posts.AddRelationAsync("writer", "authors", "author_id");
        await db.Collection<Author>("authors").AddRelationAsync("articles", "posts", "id", targetField: "author_id", many: true);
        """;

    public const string S35 = """
        var prolific = await db.Collection("authors").Query()
            .WhereRelation("posts", Filter.Gt("views", 1000))
            .Include("posts", include => include
                .As("latest_posts")
                .Where(Filter.Eq("published", true))
                .SortByDesc("createdAt")
                .Limit(5))
            .RunAsync();
        """;

    public const string S36 = """
        var stats = await posts.Aggregate()
            .Where(Filter.Eq("published", true))
            .GroupBy("author_id")
            .Count("posts")
            .Sum("views", "total_views")
            .Avg("rating", "avg_rating")
            .RunAsync();

        if (stats is AggregateResponse aggregate)
        {
            foreach (var row in aggregate.Rows)
            {
                Console.WriteLine($"{row["author_id"]}: {row["posts"]} posts, {row["total_views"]} views");
            }
        }

        var hits = await posts.SearchAsync("hybrid sqlite", limit: 20);
        """;

    public const string S37 = """
        var committed = await db.Transaction()
            .Upsert("authors", "grace", new Author("Grace", "grace@example.com"))
            .Create("posts", new Post("Compilers", "grace", Published: true))
            .Update("posts", postId, new JsonObject { ["views"] = 1001 })
            .Delete("comments", "01JFCMT")
            .CommitAsync();

        Console.WriteLine(committed switch
        {
            TransactionResponse response => $"{response.Results.Count} operations committed",
            ApiFailure { Code: ApiErrorCodes.ForeignKeyViolation } failure => $"rolled back: {failure.Message}",
            ApiFailure failure => $"rolled back: {failure.Code}",
        });
        """;

    public const string S38 = """
        var welcome = new Post("Welcome", adaId);

        await db.Transaction()
            .Create(welcome, id: "welcome")
            .Create(new Post("Second post", adaId))
            .CommitAsync();
        """;

    public const string S39 = """
        var subscribed = await posts.SubscribeAsync(new SubscribeOptions { AfterSeq = 0 });
        if (subscribed is CollectionSubscription<Post> subscription)
        {
            await using (subscription)
            {
                await foreach (var change in subscription.ReadAllAsync())
                {
                    if (change.IsOverflow)
                    {
                        Console.WriteLine($"resync needed: {change.OverflowReason}");
                        break;
                    }
                    Console.WriteLine($"{change.EventType} {change.DocumentId} seq={change.Seq} hlc={change.Raw.Hlc} {change.Document?.Title}");
                }
                Console.WriteLine(subscription.End switch
                {
                    SubscriptionClosed closed => $"closed: {closed.Reason} at {closed.LastEventId}",
                    ApiFailure failure => $"failed: {failure.Code}",
                    null => "still open",
                });
            }
        }
        """;

    public const string S40 = """
        var feed = await db.SubscribeAsync(new SubscribeOptions { Events = [ChangeEventTypes.Insert, ChangeEventTypes.Delete] });
        if (feed is ChangeSubscription changes)
        {
            await using (changes)
            {
                await foreach (var change in changes.ReadAllAsync())
                {
                    Console.WriteLine($"{change.Database}/{change.Collection} {change.EventType} {change.DocumentId}");
                }
            }
        }

        var projectFeed = await client.Projects.SubscribeAsync(projectId, new SubscribeOptions { IdleTimeout = TimeSpan.FromSeconds(45) });
        """;

    public const string S41 = """
        var files = client.Files(projectId);
        await files.CreateBucketAsync("avatars");

        await using (var upload = File.OpenRead("ada.png"))
        {
            var uploaded = await files.UploadAsync("avatars", "users/ada.png", upload, "image/png");
            Console.WriteLine(uploaded switch
            {
                ObjectInfo info => $"{info.SizeBytes} bytes, sha256 {info.Sha256}",
                ApiFailure { StatusCode: 413 } => "object too large",
                ApiFailure failure => failure.Message,
            });
        }

        var downloaded = await files.DownloadAsync("avatars", "users/ada.png");
        if (downloaded is DownloadedObject downloadedObject)
        {
            await using (downloadedObject)
            {
                await using var target = File.Create("ada-copy.png");
                await downloadedObject.Content.CopyToAsync(target);
            }
        }

        var listing = await files.ListObjectsAsync("avatars", prefix: "users/");
        await files.DeleteObjectAsync("avatars", "users/ada.png");
        """;

    public const string S42 = """
        var createOnly = await files.UploadAsync(
            "avatars",
            "users/grace.png",
            new ReadOnlyMemory<byte>([137, 80, 78, 71]),
            new UploadOptions { ContentType = "image/png", CreateOnly = true });

        if (await files.HeadObjectAsync("avatars", "users/ada.png") is ObjectHead head)
        {
            Console.WriteLine($"{head.ETag} {head.LastModified} {head.ContentLength} {head.Sha256}");

            var cached = await files.DownloadAsync("avatars", "users/ada.png", new DownloadOptions { IfNoneMatch = head.ETag });
            if (cached is DownloadedObject { NotModified: true } unchanged)
            {
                await unchanged.DisposeAsync();
            }
        }

        var firstKb = await files.DownloadAsync(
            "avatars",
            "users/ada.png",
            new DownloadOptions { Range = DownloadOptions.ByteRange(0, 1023), Inline = true });
        if (firstKb is DownloadedObject part)
        {
            await using (part)
            {
                Console.WriteLine($"{part.IsPartial} {part.ContentRange}");
            }
        }
        """;

    public const string S43 = """
        var backup = await db.CreateBackupAsync("before-migration");
        var backupId = backup switch
        {
            BackupInfo info => info.Id,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        if (await db.GetBackupListAsync() is BackupList { Schedule: { } schedule } list)
        {
            Console.WriteLine($"{list.Items.Count} backups, automatic: {schedule.Enabled}, every {schedule.IntervalHours}h");
        }

        var archive = await db.DownloadBackupAsync(backupId);
        if (archive is DownloadedBackup snapshot)
        {
            await using (snapshot)
            {
                await using var target = File.Create($"{snapshot.BackupId}.db.zst");
                await snapshot.Content.CopyToAsync(target);
                Console.WriteLine(snapshot.Sha256);
            }
        }

        Console.WriteLine(await db.RestoreBackupAsync(backupId) switch
        {
            RestoreBackupResponse restored => $"restore epoch {restored.RestoreEpoch} at seq {restored.LastSeq}",
            ApiFailure failure => failure.Code,
        });

        await db.DeleteBackupAsync(backupId);
        """;

    public const string S44 = """
        Console.WriteLine(await db.GetStorageAsync() switch
        {
            DatabaseStorageStatus status => $"{status.Tier} {status.LocalBytes} bytes, tiering={status.TieringEnabled}",
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await db.EvictAsync() switch
        {
            EvictDatabaseResponse evicted => $"{evicted.S3Key} {evicted.CompressedBytes} bytes",
            ApiFailure { Code: ApiErrorCodes.TieringDisabled } => "tiering is disabled on this node",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string Apps = """
        var component = await File.ReadAllBytesAsync("bin/practice-club.wasm");
        var deployment = await client.Apps.DeployAsync(projectId, "practice-club", new DeployAppRequest(component));
        if (deployment is HostedAppInfo app)
        {
            Console.WriteLine(app.Url);
            var request = new InvokeAppRequest("/api/goal", "7", app.Version);
            Console.WriteLine(await client.Apps.InvokeAsync(projectId, app.Name, request) switch
            {
                InvokeAppResponse result => $"{result.Status} {result.Body}",
                ApiFailure failure => failure.Message,
            });
        }
        else if (deployment is ApiFailure error)
            Console.WriteLine(error.Message);
        """;

    public const string S45 = """
        if (await client.Billing.ListPlansAsync() is IReadOnlyList<BillingPlan> plans)
        {
            foreach (var plan in plans)
            {
                Console.WriteLine($"{plan.Slug}: {plan.MonthlyPriceCents / 100m:0.##} {plan.Currency}/mo");
            }
        }

        var checkout = await session.Billing.CreateCheckoutAsync(
            "scale",
            new Uri("https://example.com/billing/success"),
            new Uri("https://example.com/billing/cancel"));

        await session.Billing.CreatePortalSessionAsync(new Uri("https://example.com/settings"));
        await session.Billing.GetSubscriptionAsync();

        Console.WriteLine(await client.Billing.GetProjectUsageAsync(projectId) switch
        {
            ProjectUsage usage => $"{usage.MonthlyRequests}/{usage.Limits.MaxMonthlyRequests} requests",
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await session.Billing.GetAccountUsageAsync() switch
        {
            AccountUsage account => $"{account.EffectivePlanSlug} ({account.SubscriptionStatus}): {account.StorageBytes}/{account.Limits.MaxStorageBytes} bytes",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string S46 = """
        Console.WriteLine(await client.Analytics.GetAnalyticsAsync(projectId, AnalyticsRange.LastDay, database: "main") switch
        {
            ProjectAnalytics analytics => $"{analytics.Totals.Requests} requests, p95 {analytics.Totals.LatencyMs.P95} ms",
            ApiFailure failure => failure.Code,
        });

        await client.Analytics.GetMetricsSummaryAsync(projectId, AnalyticsRange.LastWeek);
        """;

    public const string S47 = """
        var webhooks = client.Webhooks(projectId);

        var hook = await webhooks.CreateAsync(new CreateWebhookRequest(
            "https://example.com/hooks/terrascale",
            ["document.created", "document.updated", "backup.completed"],
            Description: "search indexer"));

        var hookId = hook switch
        {
            CreatedWebhookResponse created => created.Id,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };

        await webhooks.UpdateAsync(hookId, new UpdateWebhookRequest(Enabled: false));
        await webhooks.TestAsync(hookId);

        if (await webhooks.ListDeliveriesPageAsync(hookId, limit: 20) is ItemPage<WebhookDeliveryInfo> deliveries)
        {
            foreach (var delivery in deliveries.Items)
            {
                Console.WriteLine($"{delivery.EventType} {delivery.Status} attempts={delivery.AttemptCount}");
            }

            if (deliveries.Items.FirstOrDefault(d => d.Status == "failed") is { } failed)
            {
                await webhooks.RedeliverAsync(hookId, failed.Id);
            }

            await webhooks.ListDeliveriesPageAsync(hookId, limit: 20, before: deliveries.NextCursor);
        }

        if (await webhooks.RotateSecretAsync(hookId) is RotatedWebhookSecret rotated)
        {
            Console.WriteLine($"{rotated.Secret}, old secret valid until {rotated.PreviousSecretExpiresAt}");
        }
        """;

    public const string S48 = """
        app.MapPost("/hooks/terrascale", async (HttpRequest request) =>
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer);
            var verified = WebhookSignature.Verify(
                Environment.GetEnvironmentVariable("TS_WEBHOOK_SECRET")!,
                request.Headers[WebhookSignature.HeaderName],
                buffer.ToArray(),
                tolerance: TimeSpan.FromMinutes(5));
            return verified switch
            {
                WebhookSignatureVerified ok => Results.Text($"signed at {ok.Timestamp}"),
                WebhookSignatureRejected rejected => Results.BadRequest($"{rejected.Reason}: {rejected.Message}"),
            };
        });
        """;

    public const string S49 = """
        Console.WriteLine(await session.OAuthClients.CreateOAuthClientAsync(projectId, "cli", ["http://127.0.0.1:7777/callback"]) switch
        {
            CreatedOAuthClientResponse created => created.Client.ClientId,
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await client.Discovery.GetDiscoveryAsync() switch
        {
            DiscoveryResponse discovery => $"{discovery.Region}/{discovery.Node} -> {discovery.Endpoints.OpenApi}",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string S50 = """
        var tokens = await client.OAuthClients.ExchangeCodeAsync(
            "tsc_...",
            "code-from-callback",
            "http://127.0.0.1:7777/callback",
            "pkce-verifier");

        if (tokens is OAuthTokenResponse issued)
        {
            await client.OAuthClients.GetUserInfoAsync(issued.AccessToken);
            if (issued.RefreshToken is { } refresh)
            {
                await client.OAuthClients.RevokeTokenAsync("tsc_...", refresh, tokenTypeHint: "refresh_token");
            }
        }
        """;

    public const string S51 = """
        using var replica = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri("https://fra.terrascale.tech"),
            Token = Environment.GetEnvironmentVariable("TS_KEY"),
            Bookmark = client.LastBookmark,
        });

        await replica.Database(projectId, "main").Collection<Post>("posts").GetAsync(postId);
        """;
}
