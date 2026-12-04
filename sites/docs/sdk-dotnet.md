# .NET SDK

`TerraScale.Sdk` is the typed .NET client for TerraScale. It targets .NET 11 with C# 15.

Every call returns a C# `readonly union` outcome, such as `CreateCollectionOutcome(CollectionDefinition, ApiFailure)`. Expected failures are union cases, not exceptions, and you consume them with exhaustive `switch` expressions. Writes return an `X-TerraScale-Bookmark` that the client forwards automatically, so you read your own writes even across regions.

## Install

```sh
dotnet add package TerraScale.Sdk
```

## Connect

```csharp
using TerraScale.Sdk;

using var client = new TerraScaleClient(
    new Uri("https://terrascale.tech"),
    Environment.GetEnvironmentVariable("TS_KEY"));

var projectId = Environment.GetEnvironmentVariable("TS_PROJECT")!;
var db = client.Database(projectId, "main");
```

The token is a project API key (`ts_key_...`) or a session token (`ts_sess_...`), sent as `Authorization: Bearer`. For a local binary use `http://127.0.0.1:8080`.

Use `TerraScaleClientOptions` for full control:

```csharp
using var tuned = new TerraScaleClient(new TerraScaleClientOptions
{
    BaseUrl = new Uri("https://terrascale.tech"),
    Token = Environment.GetEnvironmentVariable("TS_KEY"),
    Timeout = TimeSpan.FromSeconds(30),
    ForwardBookmarks = true,
});
```

| Option | Default | Purpose |
| --- | --- | --- |
| `BaseUrl` | required | Absolute base URL |
| `Token` | `null` | API key or session token |
| `HttpClient` | | Bring your own `HttpClient` (not disposed by the SDK) |
| `HttpMessageHandler` | | Custom handler, disposed when `DisposeHandler` is `true` |
| `DefaultHeaders` | | Extra headers on every request |
| `Bookmark` | `null` | Initial causal bookmark |
| `ForwardBookmarks` | `true` | Send the latest bookmark on every request |
| `Timeout` | 100 s | Request timeout |
| `TimeProvider` | `TimeProvider.System` | Clock used by the SDK |

The client exposes `Auth`, `Projects`, `Billing`, `Analytics`, `OAuthClients` and `Discovery`, plus the factories `Database(projectId, database)`, `Files(projectId)` and `Webhooks(projectId)`. `WithToken(token)` and `WithHeaders(headers)` return a new client that shares the same connection pool.

## Outcomes are exhaustive unions

Every outcome is a union of the success value and `ApiFailure`:

```csharp
var created = await db.CreateCollectionAsync("notes", CollectionMode.Schemaless);

Console.WriteLine(created switch
{
    CollectionDefinition definition => $"{definition.Name} ({definition.Mode})",
    ApiFailure failure => $"{failure.StatusCode} {failure.Code}: {failure.Message} [{failure.RequestId}]",
});
```

There is no `_ =>` arm. Remove the `ApiFailure` arm and the build fails with `CS8509`, so every caller is forced to handle failures.

`ApiFailure` is itself a union of 13 cases you can switch on exhaustively:

```csharp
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
```

Extension properties give a flat view of any failure: `StatusCode`, `Code`, `Message`, `RequestId` (from `X-Request-ID`), `RetryAfterSeconds` and `IsRetryable`. `ApiErrorCodes` holds every API code as a constant, which makes property patterns readable:

```csharp
ApiFailure { Code: ApiErrorCodes.ForeignKeyViolation } failure => $"rolled back: {failure.Message}",
```

## Accounts, projects and keys

```csharp
var registered = await client.Auth.RegisterAsync("ada@example.com", "correct-horse-battery", "Ada");
var sessionToken = registered switch
{
    AuthResponse auth => auth.Token,
    ApiFailure failure => throw new InvalidOperationException(failure.Message),
};
using var session = client.WithToken(sessionToken);

var project = await session.Projects.CreateAsync("blog");
var key = await session.Projects.CreateApiKeyAsync(projectId, "backend");
Console.WriteLine(key switch
{
    CreatedApiKeyResponse created => created.Secret,
    ApiFailure failure => failure.Message,
});

await client.Projects.CreateDatabaseAsync(projectId, "main");
```

Projects, API keys and OAuth clients require a session token. `LoginAsync`, `LogoutAsync` and `GetCurrentUserAsync` complete the auth surface.

## Schema-full collections

`CollectionSchemaBuilder` builds a `CreateCollectionRequest` with typed fields, constraints, indexes and relations.

```csharp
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
```

| Method | `FieldType` | Constraints |
| --- | --- | --- |
| `Text` | `Text` | `minLength`, `maxLength`, `allowedValues` |
| `Whole` | `Whole` | `min`, `max` |
| `Real` | `Real` | `min`, `max` |
| `Bool` | `Bool` | |
| `DateTime` | `DateTime` | |
| `Json` | `Json` | |
| `Ref` | `Ref` | `onDelete`: `Restrict`, `Cascade` or `SetNull` |

Modes are `Schemaless()`, `StrictSchema()` (or `Schema()`) and `Hybrid()`. Also available: `UniqueIndex`, `Relation` and `Field(name, type, f => ...)` with the fluent `FieldBuilder` (`Required`, `Unique`, `Searchable`, `DefaultValue`, `Min`, `Max`, `Range`, `MinLength`, `MaxLength`, `Length`, `AllowedValues`, `RefCollection`, `OnDelete`).

Field names follow `^[a-z][a-z0-9_]{0,62}$`, so use snake_case such as `author_id`. `id`, `createdAt` and `updatedAt` are system fields on every document.

Add a field to a live collection:

```csharp
await db.AddFieldAsync("posts", CollectionSchemaBuilder.DefineField("category", FieldType.Text, f => f.Searchable().MaxLength(40)));
```

## Typed documents

`SdkJson.Options` serializes properties in camelCase, so map snake_case fields with `JsonPropertyName`:

```csharp
using System.Text.Json.Serialization;

public sealed record Author(string Name, string Email, string? Tier = null);

public sealed record Post(
    string Title,
    [property: JsonPropertyName("author_id")] string AuthorId,
    bool Published = false,
    long Views = 0);
```

```csharp
using System.Text.Json.Nodes;

var authors = db.Collection<Author>("authors");
var posts = db.Collection<Post>("posts");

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
```

`TypedDocument<T>` has `Id`, `CreatedAt`, `UpdatedAt`, the typed `Data`, and `RawData` with every stored key, including included relations and hybrid extras.

## Schemaless documents

`db.Collection(name)` returns an untyped `CollectionClient` that works with `JsonObject`, `JsonElement` or dictionaries:

```csharp
var events = db.Collection("events");
await events.CreateCollectionAsync(CollectionMode.Schemaless);
await events.InsertAsync(new JsonObject
{
    ["type"] = "signup",
    ["meta"] = new JsonObject { ["source"] = "web" },
});
await events.CreateIndexAsync("by_source", ["meta.source"]);
```

## Queries

```csharp
var page = await posts.Query()
    .Where(Filter.And(Filter.Eq("published", true), Filter.Gte("views", 10)))
    .Not(Filter.Contains("title", "draft"))
    .Include("author")
    .SortByDesc("views")
    .Limit(20)
    .RunAsync();

switch (page)
{
    case TypedQueryPage<Post> result:
        foreach (var item in result.Items)
        {
            Console.WriteLine($"{item.Data.Title} {item.Data.Views} {item.RawData["author"]}");
        }
        break;
    case ApiFailure failure:
        Console.WriteLine(failure.Message);
        break;
}
```

`Filter` covers `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `In`, `Contains`, `StartsWith`, `EndsWith`, `IsNull`, `IsNotNull`, `And`, `Or`, `Not` and `Relation`. Values convert implicitly from `string`, numbers, `bool`, `DateTimeOffset`, `Guid` and `JsonElement`:

```csharp
var unrated = Filter.IsNull("rating");
var channels = Filter.In("meta.channel", "web", "mobile");
var since = Filter.Gte("createdAt", DateTimeOffset.UtcNow.AddDays(-7));
```

The builder also offers `And`, `Or`, `WhereRelation`, `SortBy`, `Select`, `Offset` and `ToRequest()`. `QueryAsync(QueryRequest)` sends a raw request as documented in [Querying](/querying).

## Relationships

`Ref` fields are real SQLite foreign keys and expose relations automatically (`author_id` becomes `author`). Add named relations to existing collections with `AddRelationAsync`:

```csharp
await db.AddRelationAsync("posts", "writer", "authors", "author_id");
```

The parameters are `collection`, `name`, `targetCollection`, `localField`, `targetField` (default `"id"`) and `many` (default `false`). `CollectionClient` and `CollectionClient<T>` have the same method without the collection argument.

Include a reverse (`hasMany`) relation by naming the child collection:

```csharp
var prolific = await db.Collection("authors").Query()
    .WhereRelation("posts", Filter.Gt("views", 1000))
    .Include("posts", include => include
        .As("latest_posts")
        .Where(Filter.Eq("published", true))
        .SortByDesc("createdAt")
        .Limit(5))
    .RunAsync();
```

Single documents accept includes too: `await posts.GetAsync(postId, ["author"])`.

## Aggregations and search

```csharp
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
```

`Sum`, `Avg`, `Min` and `Max` take `(field, alias)`. `SearchAsync` runs BM25-ranked FTS5 search and returns a `TypedQueryPage<T>`.

## Transactions

```csharp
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
```

All operations commit in one SQLite transaction or none do.

## Realtime

`SubscribeAsync` opens a Server-Sent Events stream and returns a `CollectionSubscription<T>`. `ReadAllAsync` yields typed change events and reconnects with `Last-Event-ID`.

```csharp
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
```

`SubscribeOptions` has `LastEventId`, `AfterSeq`, `Reconnect` (default `true`), `ReconnectDelay` (default 1 s) and `MaxReconnectAttempts` (default 10). `change.Raw` is the untyped `CollectionChangeEvent` with `EventId`, `Seq`, `Hlc`, `OpId`, `OriginNode`, `Database`, `Collection` and `Timestamp`. See [Realtime](/realtime).

## Files

```csharp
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
```

`UploadAsync` also accepts `ReadOnlyMemory<byte>`. See [Files](/files) for key rules and limits.

## Backups and restore

```csharp
var backup = await db.CreateBackupAsync("before-migration");
var backupId = backup switch
{
    BackupInfo info => info.Id,
    ApiFailure failure => throw new InvalidOperationException(failure.Message),
};

await db.ListBackupsAsync();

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
```

See [Operations](/operations#backups-and-restore).

## Tiered storage

```csharp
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
```

`Tier` is `StorageTiers.Hot` or `StorageTiers.Cold`. Cold databases hydrate transparently on the next request.

## Billing

```csharp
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
```

Plans are `free` ($0), `pro` ($29/mo) and `scale` ($99/mo). See [Auth & Billing](/auth-and-billing#plans).

## Analytics

```csharp
Console.WriteLine(await client.Analytics.GetAnalyticsAsync(projectId, AnalyticsRange.LastDay, database: "main") switch
{
    ProjectAnalytics analytics => $"{analytics.Totals.Requests} requests, p95 {analytics.Totals.LatencyMs.P95} ms",
    ApiFailure failure => failure.Code,
});

await client.Analytics.GetMetricsSummaryAsync(projectId, AnalyticsRange.LastWeek);
```

`AnalyticsRange` has `LastHour` (`1h`), `LastDay` (`24h`), `LastWeek` (`7d`) and `LastMonth` (`30d`).

## Webhooks

```csharp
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

if (await webhooks.ListDeliveriesAsync(hookId, limit: 20) is IReadOnlyList<WebhookDeliveryInfo> deliveries)
{
    foreach (var delivery in deliveries)
    {
        Console.WriteLine($"{delivery.EventType} {delivery.Status} attempts={delivery.AttemptCount}");
    }
}
```

`CreatedWebhookResponse.Secret` (`whsec_...`) is returned once. See [Webhooks](/webhooks).

## OAuth clients and discovery

```csharp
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
```

`Discovery` also offers `GetHealthAsync`, `GetReadinessAsync`, `ListRegionsAsync`, `GetOpenIdConfigurationAsync` and `GetJwksAsync`.

## Read-your-writes bookmarks

Every database write returns `X-TerraScale-Bookmark: {originNode}:{seq}:{hlc}`. The client tracks the newest one (`client.LastBookmark`) and sends it on later requests, so a node that has not replicated your write yet waits for it before answering.

Carry a bookmark to a client pinned to another region:

```csharp
using var replica = new TerraScaleClient(new TerraScaleClientOptions
{
    BaseUrl = new Uri("https://us-1.terrascale.tech"),
    Token = Environment.GetEnvironmentVariable("TS_KEY"),
    Bookmark = client.LastBookmark,
});

await replica.Database(projectId, "main").Collection<Post>("posts").GetAsync(postId);
```

`client.SetBookmark(null)` clears it. `CausalBookmark.TryParse` parses the header value, and `CausalBookmark.HeaderName` is `X-TerraScale-Bookmark`.
