namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string S01 = """
        dotnet add package TerraScale
        """;

    public const string S02 = """
        <ItemGroup>
          <ProjectReference Include="../terrascale/sdk/dotnet/TerraScale/TerraScale.csproj" />
          <ProjectReference Include="../terrascale/sdk/dotnet/TerraScale.Generators/TerraScale.Generators.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
        </ItemGroup>
        """;

    public const string S03 = """
        using TerraScale;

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
            .Text("title", required: true, searchable: true, maxLength: 200)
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
            DatabaseDetails details => $"{details.CollectionCount} collections, {details.Tier}",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string S16 = """
        using System.Text.Json.Serialization;
        using TerraScale;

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
        using TerraScale;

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
        using TerraScale;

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

        var hits = await posts.SearchAsync("hybrid documents", limit: 20);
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
                await foreach (var item in subscription.ReadAllAsync())
                {
                    Console.WriteLine(item switch
                    {
                        ChangeResync reset => $"refresh the collection after {reset.Reason}",
                        CollectionChangeEvent<Post> { IsOverflow: true } overflow => $"stream stopped after {overflow.OverflowReason}",
                        CollectionChangeEvent<Post> change => $"{change.EventType} {change.DocumentId} seq={change.Seq} {change.Document?.Title}",
                    });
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
                await foreach (var item in changes.ReadAllAsync())
                {
                    Console.WriteLine(item switch
                    {
                        ChangeResync reset => $"refresh the database after {reset.Reason}",
                        CollectionChangeEvent change => $"{change.Database}/{change.Collection} {change.EventType} {change.DocumentId}",
                    });
                }
            }
        }

        var projectFeed = await client.Projects.SubscribeAsync(projectId, new SubscribeOptions { IdleTimeout = TimeSpan.FromSeconds(45) });
        """;

    public const string S41 = """
        var files = client.Files(projectId);
        var bucket = await files.CreateBucketAsync("avatars") switch
        {
            BucketInfo created => created.Name,
            ApiFailure { Code: ApiErrorCodes.Conflict } => "avatars",
            ApiFailure failure => Report<string>(failure),
        };
        if (bucket is null) return;

        await using var upload = File.OpenRead("ada.png");
        var uploaded = await files.UploadAsync(bucket, "users/ada.png", upload, "image/png") switch
        {
            ObjectInfo info => info,
            ApiFailure failure => Report<ObjectInfo>(failure),
        };
        if (uploaded is null) return;
        Console.WriteLine($"{uploaded.SizeBytes} bytes, sha256 {uploaded.Sha256}");

        await using var download = await files.DownloadAsync(bucket, uploaded.Key) switch
        {
            DownloadedObject data => data,
            ApiFailure failure => Report<DownloadedObject>(failure),
        };
        if (download is null) return;
        await using (var target = File.Create("ada-copy.png"))
        {
            await download.Content.CopyToAsync(target);
        }

        Console.WriteLine(await files.ListObjectsAsync(bucket, prefix: "users/") switch
        {
            IReadOnlyList<ObjectInfo> items => $"{items.Count} objects on this page",
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S42 = """
        Console.WriteLine(await files.UploadAsync(
            bucket,
            "users/grace.png",
            await File.ReadAllBytesAsync("grace.png"),
            new UploadOptions { ContentType = "image/png", CreateOnly = true }) switch
        {
            ObjectInfo info => info.Key,
            ApiFailure { Code: ApiErrorCodes.PreconditionFailed } => "grace.png already exists",
            ApiFailure failure => failure.Message,
        });

        var head = await files.HeadObjectAsync(bucket, uploaded.Key) switch
        {
            ObjectHead metadata => metadata,
            ApiFailure failure => Report<ObjectHead>(failure),
        };
        if (head is null) return;
        Console.WriteLine($"{head.ETag} {head.LastModified} {head.ContentLength} {head.Sha256}");

        await using var cached = await files.DownloadAsync(bucket, uploaded.Key, new DownloadOptions { IfNoneMatch = head.ETag }) switch
        {
            DownloadedObject data => data,
            ApiFailure failure => Report<DownloadedObject>(failure),
        };
        if (cached is null) return;
        Console.WriteLine(cached.NotModified);

        var link = await files.CreateUploadLinkAsync(bucket, "users/ada.png",
            new UploadLinkOptions { ContentType = "image/png", MaxBytes = 5_000_000, ExpiresIn = TimeSpan.FromMinutes(5) });
        var copied = await files.CopyAsync(bucket, uploaded.Key, "archive/ada.png", new CopyObjectOptions { CreateOnly = true });

        await using var part = await files.DownloadAsync(bucket, uploaded.Key,
            new DownloadOptions { Range = DownloadOptions.ByteRange(0, 1023), Inline = true }) switch
        {
            DownloadedObject data => data,
            ApiFailure failure => Report<DownloadedObject>(failure),
        };
        if (part is null) return;
        Console.WriteLine($"{part.IsPartial} {part.ContentRange}");

        using var guarded = client.WithHeaders([new("If-Match", $"\"{uploaded.Sha256}\"")]);
        Console.WriteLine(await guarded.Files(projectId).DeleteObjectAsync(bucket, uploaded.Key) switch
        {
            DeletedResponse deleted => deleted.Id,
            ApiFailure { Code: ApiErrorCodes.PreconditionFailed } => "content changed, kept the current object",
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S43 = """
        var backup = await db.CreateBackupAsync("before-migration") switch
        {
            BackupInfo info => info,
            ApiFailure failure => throw new InvalidOperationException(failure.Message),
        };
        Console.WriteLine($"{backup.Id} {backup.Format} depth {backup.ChainDepth}");

        if (await db.GetBackupListAsync() is BackupList { Schedule: { } schedule } list)
        {
            Console.WriteLine($"{list.Items.Count} backups, automatic: {schedule.Enabled}, every {schedule.IntervalHours}h");
        }

        var archive = await db.DownloadBackupAsync(backup.Id);
        if (archive is DownloadedBackup snapshot)
        {
            await using (snapshot)
            {
                await using var target = File.Create($"{snapshot.BackupId}.db.zst");
                await snapshot.Content.CopyToAsync(target);
                Console.WriteLine(snapshot.Sha256);
            }
        }

        Console.WriteLine(await db.RestoreBackupAsync(backup.Id) switch
        {
            RestoreBackupResponse restored => $"Restored {restored.DatabaseName}",
            ApiFailure failure => failure.Code,
        });

        await db.DeleteBackupAsync(backup.Id);
        """;

    public const string S44 = """
        Console.WriteLine(await db.GetStorageAsync() switch
        {
            DatabaseStorageStatus status => $"{status.Tier} {status.LocalBytes} bytes, tiering={status.TieringEnabled}",
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await db.EvictAsync() switch
        {
            EvictDatabaseResponse evicted => $"{evicted.CompressedBytes} bytes",
            ApiFailure { Code: ApiErrorCodes.TieringDisabled } => "cold storage is unavailable",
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
        Console.WriteLine(await client.Billing.ListPlansAsync() switch
        {
            IReadOnlyList<BillingPlan> plans => string.Join(", ", plans.Select(p => $"{p.Slug}: {p.MonthlyPriceCents / 100m:0.##} {p.Currency}/mo")),
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await session.Billing.GetSubscriptionAsync() switch
        {
            BillingSubscription sub => $"{sub.PlanSlug} ({sub.Status})",
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await client.Billing.GetProjectUsageAsync(projectId) switch
        {
            ProjectUsage { Limits.MaxMonthlyRequests: > 0 } usage => $"{usage.MonthlyRequests}/{usage.Limits.MaxMonthlyRequests} database operations",
            ProjectUsage usage => $"{usage.MonthlyRequests} database operations",
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await session.Billing.GetAccountUsageAsync() switch
        {
            AccountUsage account => $"{account.EffectivePlanSlug} ({account.SubscriptionStatus}): {account.StorageBytes}/{account.Limits.MaxStorageBytes} bytes",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string BillingRedirect = """
        var billingUrl = new Uri("https://terrascale.tech/app/billing");
        var redirect = manageExistingSubscription
            ? await session.Billing.CreatePortalSessionAsync(billingUrl) switch
            {
                BillingPortalSession portal => portal.Url,
                ApiFailure failure => Report<string>(failure),
            }
            : await session.Billing.CreateCheckoutAsync("hobby", new Uri(billingUrl, "?checkout=success"), new Uri(billingUrl, "?checkout=canceled")) switch
            {
                CheckoutSession checkout => checkout.Url,
                ApiFailure failure => Report<string>(failure),
            };
        if (redirect is null) return;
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
            Description: "search indexer",
            Database: "main"));

        var createdHook = hook switch
        {
            CreatedWebhookResponse created => created,
            ApiFailure failure => Report<CreatedWebhookResponse>(failure),
        };
        if (createdHook is null) return;
        var hookId = createdHook.Id;

        Console.WriteLine(await webhooks.TestAsync(hookId) switch
        {
            WebhookDeliveryInfo ping => ping.Status,
            ApiFailure failure => failure.Message,
        });

        var deliveries = await webhooks.ListDeliveriesPageAsync(hookId, limit: 20) switch
        {
            ItemPage<WebhookDeliveryInfo> items => items,
            ApiFailure failure => Report<ItemPage<WebhookDeliveryInfo>>(failure),
        };
        if (deliveries is null) return;
        foreach (var delivery in deliveries.Items)
        {
            Console.WriteLine($"{delivery.EventType} {delivery.Status} attempts={delivery.AttemptCount}");
        }

        if (deliveries.Items.FirstOrDefault(d => d.Status == "failed") is { } failed)
        {
            Console.WriteLine(await webhooks.RedeliverAsync(hookId, failed.Id) switch
            {
                WebhookDeliveryInfo retry => retry.Status,
                ApiFailure failure => failure.Message,
            });
        }

        var rotatedHook = await webhooks.RotateSecretAsync(hookId) switch
        {
            RotatedWebhookSecret result => result,
            ApiFailure failure => Report<RotatedWebhookSecret>(failure),
        };
        if (rotatedHook is null) return;
        Console.WriteLine($"Old secret valid until {rotatedHook.PreviousSecretExpiresAt}");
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
        const string redirectUri = "http://127.0.0.1:7777/callback";
        var clientId = await session.OAuthClients.CreateOAuthClientAsync(projectId, "cli", [redirectUri]) switch
        {
            CreatedOAuthClientResponse created => created.Client.ClientId,
            ApiFailure failure => Report<string>(failure),
        };
        if (clientId is null) return;

        Console.WriteLine(await client.Discovery.GetDiscoveryAsync() switch
        {
            DiscoveryResponse discovery => $"{discovery.Region} -> {discovery.Endpoints.OpenApi}",
            ApiFailure failure => failure.Code,
        });
        """;

    public const string S50 = """
        var tokens = await client.OAuthClients.ExchangeCodeAsync(clientId, code, redirectUri, verifier) switch
        {
            OAuthTokenResponse issued => issued,
            ApiFailure failure => Report<OAuthTokenResponse>(failure),
        };
        if (tokens is null) return;

        Console.WriteLine(await client.OAuthClients.GetUserInfoAsync(tokens.AccessToken) switch
        {
            OidcUserInfo user => user.Subject,
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await client.OAuthClients.RevokeTokenAsync(clientId, tokens.RefreshToken ?? tokens.AccessToken) switch
        {
            OAuthRevokeResponse result => result.Revoked.ToString(),
            ApiFailure failure => failure.Message,
        });
        """;

    public const string S51 = """
        using var frankfurt = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri("https://fra.terrascale.tech"),
            Token = Environment.GetEnvironmentVariable("TS_KEY"),
            Bookmark = client.LastBookmark,
        });

        await frankfurt.Database(projectId, "main").Collection<Post>("posts").GetAsync(postId);
        """;
}
