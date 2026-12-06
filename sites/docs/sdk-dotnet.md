# .NET SDK

`TerraScale.Sdk` is the typed .NET client for TerraScale. It targets .NET 11 with C# 15.

Every call returns a C# `readonly union` outcome, such as `CreateCollectionOutcome(CollectionDefinition, ApiFailure)`. Expected failures are union cases, not exceptions, and you consume them with exhaustive `switch` expressions. Writes return an `X-TerraScale-Bookmark` that the client forwards automatically, so you read your own writes even across regions.

## Install

```sh
dotnet add package TerraScale.Sdk
```

The package id is `TerraScale.Sdk`, version `0.1.0`, MIT licensed, with symbols published as a `.snupkg`. To use the SDK from a checkout instead, reference the project directly:

```sh
dotnet add reference sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj
```

## Connect

```csharp
using TerraScale.Sdk;

using var client = new TerraScaleClient(
    new Uri("https://terrascale.tech"),
    Environment.GetEnvironmentVariable("TS_KEY"));

var db = client.Database("main");
```

The token is a project API key (`ts_key_...`) or a session token (`ts_sess_...`), sent as `Authorization: Bearer`. For a local binary use `http://127.0.0.1:8080`.

With an API key, `client.Database(name)` calls the short `/databases/{name}/...` routes and the project is inferred from the key. With a user session or OAuth token, name the project: `client.Database(projectId, "main")` calls `/projects/{projectId}/databases/main/...`. Both return the same `DatabaseClient`. See [Routes and credentials](/data-model#routes-and-credentials).

```csharp
using var sessionClient = new TerraScaleClient(new Uri("https://terrascale.tech"), Environment.GetEnvironmentVariable("TS_TOKEN"));
var projectId = Environment.GetEnvironmentVariable("TS_PROJECT")!;
var scoped = sessionClient.Database(projectId, "main");
```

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

JSON requests buffer the whole response inside `Timeout`, so a server that stalls mid-body fails with `RequestTimedOut` instead of hanging. When the SDK creates its own handler, pooled connections are recycled every 2 minutes (`TerraScaleClient.PooledConnectionLifetime`) so DNS changes and region failovers are picked up.

The client exposes `Auth`, `Projects`, `Billing`, `Analytics`, `OAuthClients`, `Discovery` and `Databases`, plus the factories `Database(database)` or `Database(projectId, database)`, `Files()` or `Files(projectId)`, and `Webhooks(projectId)`.

`client.Databases` manages the API key's own project through the short `/databases` routes:

```csharp
await client.Databases.CreateAsync("analytics");

Console.WriteLine(await client.Databases.ListAsync() switch
{
    IReadOnlyList<DatabaseInfo> databases => string.Join(", ", databases.Select(database => database.Name)),
    ApiFailure failure => failure.Code,
});

await client.Databases.GetAsync("main");
await client.Databases.DeleteAsync("analytics");
```

`ListAsync(PageOptions)` returns one page with a cursor, as described in [Pagination](#pagination).

### Tokens

| Member | Effect |
| --- | --- |
| `WithToken(token)` | New client with its own token that shares the connection pool. Dispose it when done; the pool stays open |
| `WithHeaders(headers)` | New client with extra default headers, same pool |
| `SetToken(token)`, `UpdateToken(token)` | Change this client's token in place |
| `Token` | The current token |

`RegisterAsync` and `LoginAsync` do not change the client's token unless you pass `persistToken: true`. A `TerraScaleClient` shared across users, such as a singleton in a web app, therefore never picks up one user's session by accident. Use `WithToken` per user instead.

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

Extension properties give a flat view of any failure: `StatusCode`, `Code`, `Message`, `RequestId` (from `X-Request-ID`), `RetryAfterSeconds` and `IsRetryable`. `IsRetryable` is `true` for `RateLimited`, `ServerFailure`, `TransportFailure`, `RequestTimedOut` and `ServiceUnavailable`, except a `503 feature_unavailable`, which will not change on retry.

`ApiErrorCodes` holds every API code as a constant, which makes property patterns readable:

```csharp
ApiFailure { Code: ApiErrorCodes.ForeignKeyViolation } failure => $"rolled back: {failure.Message}",
```

| Code | Status | Case |
| --- | --- | --- |
| `InsufficientScope` | 403 | `Forbidden`. The API key lacks the scope, see [Scopes](/auth-and-billing#scopes) |
| `OwnerSessionRequired` | 403 | `Forbidden`. The route needs the owner's session, not an API key |
| `CsrfBlocked` | 403 | `Forbidden`. A cookie-authenticated write came from another origin |
| `PlanLimitExceeded` | 402 | `PlanLimitExceeded`. A [quota](/auth-and-billing#quotas) is full |
| `PreconditionFailed` | 412 | `UnexpectedResponse`. `If-Match`, `expectedUpdatedAt` or create-only upload failed |
| `PayloadTooLarge` | 413 | `PayloadTooLarge`. Request body over its cap |
| `DatabaseBusy` | 409 | `Conflict`. A database, project or account delete hit a database with active readers. Retry shortly |
| `AuthBusy`, `ColdStorageUnavailable` | 503 | `ServiceUnavailable`. Auth is saturated, or cold storage is unreachable during a hydrate. Retry after `RetryAfterSeconds` |
| `InternalError` | 500 | `ServerFailure` |

Every constant's value is the snake_case of its name, such as `ApiErrorCodes.DatabaseBusy = "database_busy"`. The full set:

| Area | Constants |
| --- | --- |
| General | `ValidationError`, `Unauthorized`, `Forbidden`, `NotFound`, `Conflict`, `RateLimited`, `PayloadTooLarge`, `PreconditionFailed`, `InvalidCursor`, `InvalidLimit`, `InvalidRange`, `InternalError`, `ServerError`, `ServiceUnavailable`, `ServerShuttingDown`, `FeatureUnavailable`, `UnsupportedMediaType` |
| Auth and accounts | `InvalidCredentials`, `OwnerSessionRequired`, `InsufficientScope`, `CsrfBlocked`, `AuthBusy`, `SessionNotFound`, `UserNotFound`, `CredentialsRevoked`, `InvalidReturnUrl`, `ProviderNotSupported`, `ProviderNotConfigured` |
| Projects and keys | `ProjectNotFound`, `ProjectDeleted`, `KeyNotFound`, `ApiKeyRevoked` |
| OAuth | `OAuthClientNotFound`, `PublicClient`, `InvalidRequest`, `InvalidClient`, `InvalidGrant`, `InvalidScope`, `InvalidToken`, `UnsupportedGrantType`, `UnsupportedTokenType`, `TemporarilyUnavailable` |
| Billing | `PlanLimitExceeded`, `PlanNotFound`, `PlanNotPurchasable`, `BillingNotConfigured`, `NoBillingCustomer` |
| Databases and documents | `DatabaseNotFound`, `InvalidDatabase`, `DatabaseBusy`, `DatabaseDeleted`, `CollectionNotFound`, `CollectionExists`, `DocumentNotFound`, `IndexNotFound`, `UniqueViolation`, `ForeignKeyViolation`, `StorageError` |
| Backups and tiering | `BackupNotFound`, `BackupConflict`, `BackupCorrupt`, `BackupTooLarge`, `EvictionConflict`, `DatabaseEmpty`, `TieringDisabled`, `StorageUnavailable`, `ColdStorageUnavailable`, `SnapshotCorrupt`, `SnapshotStale` |
| Files | `BucketNotFound`, `ObjectNotFound`, `ObjectTooLarge`, `InvalidKey`, `ObjectStorageError`, `ObjectStorageUnavailable` |
| Webhooks | `WebhookNotFound`, `WebhookLimitExceeded`, `WebhookPingRateLimited`, `DeliveryInProgress` |
| Realtime | `RealtimeCapacityExceeded`, `InvalidEvents`, `InvalidDocumentId`, `InvalidEventStream` |
| Produced by the SDK | `InvalidJson` and `EmptyResponse` (unreadable success body), `InvalidDocument` (typed document does not deserialize) |

`TransportFailure` and `RequestTimedOut` have no server code; their `Code` is `transport_failure` and `timeout`. A status without a body code falls back to the status's code (`412` gives `precondition_failed`, `503` gives `service_unavailable`, an unmapped `4xx` gives `http_{status}`).

Paths are validated before a request is sent. An empty, `.` or `..` segment, or one containing `\` or a NUL character, returns `ValidationFailed` with `ApiErrorCodes.ValidationError` and no request is made. A document id of `..` can therefore never turn `DeleteAsync` into a collection delete.

## Accounts, projects and keys

Account, project, key and OAuth client management needs a session token. API keys get `403 owner_session_required` there.

```csharp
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
```

`session` is a second client that carries the session token and shares `client`'s connection pool, so `client` keeps its own token (here the `TS_KEY` API key). To make `client` itself switch to the new session, pass `persistToken: true`:

```csharp
await client.Auth.LoginAsync("ada@example.com", "correct-horse-battery", persistToken: true);
```

`LogoutAsync` and `GetCurrentUserAsync` complete the basic auth surface.

### Account lifecycle

```csharp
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
```

| Method | Route |
| --- | --- |
| `UpdateMeAsync(name)` | `PATCH /auth/me` |
| `DeleteMeAsync()` | `DELETE /auth/me` |
| `ChangePasswordAsync(currentPassword, newPassword)` | `POST /auth/password` |
| `ListSessionsAsync()` | `GET /auth/sessions`, returns `AccountSession(Id, CreatedAt, ExpiresAt, Current)` |
| `RevokeSessionAsync(sessionId)` | `DELETE /auth/sessions/{sessionId}` |
| `LogoutAllAsync()` | `POST /auth/logout-all` |
| `SocialStartUrl(provider, next)` | Builds the `/auth/social/{provider}/start` URL as a `SocialStartUrlOutcome(Uri, ApiFailure)`, without a request |

`LogoutAllAsync` revokes every session including the current one, so the client's session token stops working afterwards. `DeleteMeAsync` deletes the account and every project it owns. Neither changes the client's `Token`. See [Account lifecycle](/auth-and-billing#account-lifecycle).

### Projects and scoped keys

```csharp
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
```

Pass `null` scopes, or use the two-argument overload, for a full-access key. `CreateApiKeyAsync(projectId, new CreateApiKeyRequest(name) { Scopes = ..., ExpiresAt = ... })` is the request-object form. `RotateApiKeyAsync` keeps the key's id, name, scopes and expiry and returns a new secret. See [Scopes](/auth-and-billing#scopes).

### Pagination

The list methods keep their no-argument overloads, which return the first page as a list. Pass `PageOptions(Limit, Cursor)` to get a `ListPageOutcome<T>` with an `ItemPage<T>(Items, NextCursor)` and `HasMore`:

```csharp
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
```

The outcome is switched in a helper rather than inside the loop body. The current C# 15 preview compiler reports a spurious `CS8655` nullable warning for a switch over an awaited union inside a loop, which `TreatWarningsAsErrors` turns into an error.

| Pages | Method |
| --- | --- |
| Projects | `Projects.ListAsync(page)` |
| API keys | `Projects.ListApiKeysAsync(projectId, page)` |
| Databases | `Projects.ListDatabasesAsync(projectId, page)` |
| OAuth clients | `OAuthClients.ListOAuthClientsAsync(projectId, page)` |
| Buckets | `files.ListBucketsAsync(page)` |
| Objects | `files.ListObjectsAsync(bucket, page, prefix)` |
| Webhook deliveries | `webhooks.ListDeliveriesPageAsync(webhookId, limit, before)` |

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

### Schema evolution

```csharp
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
```

`DropFieldAsync` and `DropRelationAsync` return the updated `CollectionDefinition`. `CollectionClient` and `CollectionClient<T>` have `DropFieldAsync(field)`, `DropRelationAsync(relation)` and `ListIndexesAsync()` without the collection argument. `ListIndexesAsync` includes the implicit `{field}_unique` index behind every unique field. `client.Projects.GetDatabaseAsync(projectId, database)` returns the same `DatabaseDetails` as `db.GetDetailsAsync()`. See [Schema evolution](/data-model#schema-evolution).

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

### Conditional writes and `$unset`

`UpdateOptions` makes an update conditional on the `updatedAt` you last read, removes fields, or both. `DeleteAsync(id, expectedUpdatedAt)` does the same for deletes.

```csharp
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
```

A mismatch returns `412 precondition_failed`, which arrives as `UnexpectedResponse` with `Code` `ApiErrorCodes.PreconditionFailed`. See [Optimistic concurrency](/data-model#optimistic-concurrency).

### Bulk updates and deletes

```csharp
Console.WriteLine(await posts.BulkUpdateAsync(Filter.Lt("views", 10), new JsonObject { ["published"] = false }) switch
{
    BulkWriteResponse bulk => $"{bulk.Affected} of {bulk.Matched} updated",
    ApiFailure failure => failure.Code,
});

await posts.BulkDeleteAsync(Filter.And(Filter.Eq("published", false), Filter.Lt("views", 1)));
```

Both need a `where` filter and, with an API key, the `write` scope. They run atomically, and a filter matching more than 1000 documents fails with `400 validation_error`. `db.BulkUpdateAsync(collection, BulkUpdateRequest)` and `db.BulkDeleteAsync(collection, BulkDeleteRequest)` take the raw request. See [Bulk updates and deletes](/data-model#bulk-updates-and-deletes).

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

### List, count and get

`ListAsync` calls `GET .../documents`, so it suits simple reads and caching proxies. `CountAsync` returns the number of matches without fetching them:

```csharp
var latest = await posts.ListAsync(new ListDocumentsOptions
{
    Where = Filter.And(Filter.Eq("published", true), Filter.Gte("views", 10)),
    Sort = [new SortSpec("views", SortDirection.Desc), new SortSpec("title")],
    Include = ["author"],
    Select = ["title", "views"],
    Limit = 20,
    IncludeTotal = false,
});

var count = await posts.CountAsync(Filter.Eq("published", true)) switch
{
    long matches => matches,
    ApiFailure failure => throw new InvalidOperationException(failure.Message),
};

var one = await posts.GetAsync(postId, new GetDocumentOptions(Include: ["author"], Select: ["title", "views"]));
```

`ListDocumentsOptions` also takes `Offset` and `Cursor`. `ListAsync` returns `QueryTypedDocumentsOutcome<T>` (`TypedQueryPage<T>` or `ApiFailure`), `CountAsync` returns `CountDocumentsOutcome` (`long` or `ApiFailure`) and `GetAsync` returns `GetTypedDocumentOutcome<T>`. `Select` keeps only the named top-level data keys plus included relations; with a typed client, properties you did not select get their defaults. The untyped `CollectionClient` has the same methods. The .NET SDK builds filters with `Filter` rather than the JSON shorthand; both reach the server as the same [filter AST](/querying#canonical-filters).

### Query builder

```csharp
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
```

`Filter` covers `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `In`, `NotIn`, `Contains`, `IContains`, `StartsWith`, `EndsWith`, `ArrayContains`, `Exists`, `IsNull`, `IsNotNull`, `And`, `Or`, `Not` and `Relation`. `Contains`, `StartsWith` and `EndsWith` are case-sensitive; `IContains` ignores case. Values convert implicitly from `string`, numbers, `bool`, `DateTimeOffset`, `Guid` and `JsonElement`:

```csharp
var unrated = Filter.IsNull("rating");
var channels = Filter.In("meta.channel", "web", "mobile");
var notSpam = Filter.NotIn("author_id", "spam-bot", "test-user");
var intro = Filter.ArrayContains("tags", "intro");
var rated = Filter.Exists("rating");
var titled = Filter.IContains("title", "terrascale");
var since = Filter.Gte("createdAt", TimeProvider.System.GetUtcNow().AddDays(-7));
```

The builder also offers `And`, `Or`, `WhereRelation`, `SortBy`, `Select`, `Offset` and `ToRequest()`. `QueryAsync(QueryRequest)` sends a raw request as documented in [Querying](/querying).

`FirstAsync()` runs the query with a limit of 1 and adds a not-found case to the union:

```csharp
Console.WriteLine(await posts.Query().Where(Filter.Eq("published", true)).SortByDesc("views").FirstAsync() switch
{
    TypedDocument<Post> top => top.Data.Title,
    NoDocumentFound missing => $"no published posts in {missing.Collection}",
    ApiFailure failure => failure.Code,
});
```

### Cursor pagination

`After(cursor)` continues from the previous page's `NextCursor`, and `IncludeTotal(false)` skips the count query:

```csharp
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
```

Keep the filter and sort identical between pages. See [Pagination](/querying#pagination).

## Relationships

`Ref` fields are real SQLite foreign keys and expose relations automatically (`author_id` becomes `author`). Add named relations to existing collections with `AddRelationAsync`:

```csharp
await db.AddRelationAsync("posts", "writer", "authors", "author_id");
```

The parameters are `collection`, `name`, `targetCollection`, `localField`, `targetField` (default `"id"`) and `many` (default `false`). `CollectionClient` and `CollectionClient<T>` have the same positional overload without the collection argument, plus one that takes a `RelationDefinition`:

```csharp
await posts.AddRelationAsync("writer", "authors", "author_id");
await db.Collection<Author>("authors").AddRelationAsync("articles", "posts", "id", targetField: "author_id", many: true);
```

`CollectionClient<T>.CreateCollectionAsync(CollectionMode.Schemaless)` creates the collection with just a mode, like the untyped client.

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

var hits = await posts.Search("hybrid sqlite")
    .Where(Filter.Eq("published", true))
    .Include("author")
    .Select("title", "views")
    .Limit(20)
    .IncludeTotal(false)
    .RunAsync();

var raw = await posts.SearchAsync(new SearchRequest("hybrid sqlite", Limit: 10, Where: Filter.Gte("views", 100)));
```

`Sum`, `Avg`, `Min` and `Max` take `(field, alias)`. `Search(query)` returns a `DocumentSearch<T>` builder with `Where`, `And`, `Or`, `Not`, `Include`, `Select`, `Limit` (1 to 200, default 20), `Offset`, `IncludeTotal` and `ToRequest()`. `RunAsync()` and `SearchAsync(SearchRequest)` run BM25-ranked FTS5 search through `POST .../search` and return `SearchTypedDocumentsOutcome<T>` (`TypedQueryPage<T>` or `ApiFailure`). `SearchAsync(query, limit, offset)` remains for plain text searches.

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

All operations commit in one SQLite transaction or none do. Every `Create` overload takes an optional `id`, such as `.Create("posts", new Post("Welcome", adaId), id: "welcome")`; without one the server generates the id.

## Live queries

`db.Live()` returns a `LiveClient` that holds one [TerraScale Live](/realtime#terrascale-live) stream (`POST /databases/{database}/live`) for up to 16 queries, documents, searches and aggregates. It applies every frame, verifies digests, and reconnects with resume, so each query always holds the current result. Dispose it to close the stream.

```csharp
await using var live = db.Live();

using var top = live.Query<Post>("top", "posts", q => q
    .Where(Filter.Eq("published", true))
    .Include("author")
    .SortByDesc("views")
    .Limit(20)
    .Total());

using var one = live.Document<Post>("welcome", "posts", "welcome", select: ["title", "views"]);
using var hits = live.Search<Post>("hits", "posts", new SearchRequest("hybrid sqlite", Limit: 10));
using var byAuthor = live.Aggregate("by_author", "posts", a => a
    .Where(Filter.Eq("published", true))
    .GroupBy("author_id")
    .Count("posts")
    .Sum("views", "views"));

top.Changed += () => Console.WriteLine($"{top.Current.Status}: {top.Current.Items.Count} of {top.Current.Total}");
```

| `LiveClient` method | Returns | Live query kind |
| --- | --- | --- |
| `Query<T>(name?, collection, configure)` | `LiveQuery<T>` | `list`. The builder has `Where`, `And`, `Or`, `Not`, `WhereRelation`, `SortBy`, `SortByDesc`, `Include`, `Select`, `Limit` (1 to 500, default 50) and `Total` |
| `Document<T>(name, collection, id, include, select)` | `LiveQuery<T>` | `document`, with zero or one row |
| `Search<T>(name, collection, SearchRequest)` | `LiveQuery<T>` | `search` |
| `Aggregate(name, collection, AggregateRequest)` or `Aggregate(name, collection, a => a...)` | `LiveAggregateQuery` | `aggregate` |

Each method also has an untyped form returning `LiveQuery` over `StoredDocument` rows (`LiveResult`, `LiveChange`, `LiveOp`, `RowInserted`, `RowUpdated`). The name is the stream alias; `Query` generates one when you omit it. Disposing a query removes it from the stream, and adding or removing queries reopens the stream after `Debounce`, resuming the others from their digests. `live.Status`, `live.Watermark` and `live.QueryNames` describe the session.

### Current results and changes

Every query offers three views of the same state:

| Member | Use |
| --- | --- |
| `Current` | The latest `LiveResult<T>(Items, ById, Total, Status, Watermark, Error)` snapshot, safe to read from any thread |
| `Changed` | An event raised after every change, for UI binding |
| `ChangesAsync(ct)` | An `IAsyncEnumerable<LiveChange<T>>` that starts with a `LiveReset<T>` and then yields one `LiveDelta<T>` per frame |

`LiveChange<T>` and `LiveOp<T>` are closed unions, so a `switch` without a discard is checked for exhaustiveness by the compiler:

```csharp
await foreach (var change in top.ChangesAsync())
{
    switch (change)
    {
        case LiveReset<Post> reset:
            Render(reset.Result.Items);
            break;
        case LiveDelta<Post> delta:
            foreach (var op in delta.Ops)
            {
                Console.WriteLine(op switch
                {
                    RowInserted<Post> inserted => $"insert {inserted.Id} after {inserted.AfterId ?? "start"}: {inserted.Row.Data.Title}",
                    RowUpdated<Post> updated => $"update {updated.Id}: {string.Join(", ", updated.Patches.Select(Describe))}",
                    RowRemoved removed => $"remove {removed.Id}",
                    RowMoved moved => $"move {moved.Id} after {moved.AfterId ?? "start"}",
                });
            }
            Console.WriteLine($"total {delta.Total} at seq {delta.Watermark?.Seq}");
            break;
        case LiveFailed failed:
            Console.WriteLine($"{failed.Error.Code}: {failed.Error.Message} (retryable: {failed.Error.Retryable})");
            break;
    }
}

static string Describe(LiveFieldPatch patch) => patch switch
{
    LiveFieldSet set => $"{string.Join('.', set.Path)} = {set.Value}",
    LiveFieldRemoved removed => $"{string.Join('.', removed.Path)} removed",
};

static void Render(IReadOnlyList<TypedDocument<Post>> rows) => Console.WriteLine(rows.Count);
```

Ops in a delta are ordered for direct application to a list: every `RowRemoved` first, then inserts, moves and updates in the new result order. `AfterId` is the id of the row that now precedes it, or `null` for the first position, and always names a row already placed. `RowUpdated` carries the merged row plus the field patches (paths such as `["data", "views"]`). `LiveAggregateQuery.ChangesAsync` yields a full `LiveAggregateResult(Rows, Status, Watermark, Error)` per change.

`LiveWatermark(Epoch, Node, Seq, Vector)` is the frame's `w` object: `SeqOf(node)` reads the version vector and `Covers(bookmark)` tells whether a write's `CausalBookmark` is visible.

| `LiveSessionOptions` | Default | Purpose |
| --- | --- | --- |
| `Debounce` | 16 ms | Wait before reopening the stream after queries are added or removed |
| `ReconnectDelay` | 500 ms | Base reconnect backoff, doubled per attempt |
| `MaxReconnectDelay` | 30 s | Backoff ceiling. A server `retry:` is honoured |
| `MaxReconnectAttempts` | `int.MaxValue` | Attempts before the session fails with `live_reconnect_exhausted` |
| `IdleTimeout` | 60 s | Reconnect when nothing, not even a heartbeat, arrives for this long |
| `MutationTimeout` | 15 s | How long an optimistic mutation waits for the stream to confirm it |

Per-query server errors (`invalid_query`, `collection_not_found`, `limit_exceeded`, ...) arrive as `LiveFailed` on that query only. A `revoked` event fails every query with `LiveErrorCodes.Revoked` (`live_revoked`) and a `closed` event with `LiveErrorCodes.Closed` (`live_closed`), each with the server reason, such as `api_key_revoked` or `database_deleted`, as the message. A row that does not deserialize into `T` sets `Error` to `invalid_document`. `shutdown` reconnects, normally to another node. See [Lifecycle events](/realtime#lifecycle-events).

### Optimistic mutations

`InsertAsync`, `UpdateAsync` and `DeleteAsync` on a `LiveQuery<T>` write through the normal document routes and overlay the change on that query at once, so `Current` and `Changed` reflect it before the server answers:

```csharp
var outcome = await top.InsertAsync(new Post("Draft", adaId, Published: true));
await top.UpdateAsync(postId, new JsonObject { ["views"] = 100, ["$unset"] = new JsonArray("rating") });
await top.DeleteAsync("old-post");

Console.WriteLine(outcome switch
{
    MutationSettled settled => $"{settled.Id} is in the stream",
    MutationRejected rejected => $"{rejected.Id} rolled back: {rejected.Failure.Code}",
    MutationTimedOut timedOut => $"{timedOut.Id} written but not yet seen, overlay removed",
});
```

An insert gets a client ULID unless the document has an `id`, and appears at the top of the list until the server row replaces it. Each call returns a `LiveMutationOutcome` union: `MutationSettled` once a frame's watermark covers the write's `X-TerraScale-Bookmark` (`LiveWatermark.Covers`), `MutationRejected` with the `ApiFailure` when the write fails, and `MutationTimedOut` when the write succeeded but no frame covered it within `MutationTimeout`. A rejected or timed-out mutation is rolled back from the overlay, and cancelling the call rolls it back too.

### Datastar and server rendering

A server-rendered app can stream a live query straight into the page with Datastar. `DatastarWriter` (`TerraScale.Endpoints.Datastar`) has an `eventId` overload of `PatchComponentAsync`, `PatchElementsAsync`, `RemoveElementsAsync` and `PatchSignalsAsync`, so every patch carries the `{node}:{epoch}:{seq}` of the frame it came from. Map `LiveReset<T>` to one full list render and each `LiveOp<T>` to one patch: `RowRemoved` to `RemoveElementsAsync`, `RowInserted` and `RowMoved` to a row render placed `After` the `AfterId` row (or `Prepend` when it is `null`), and `RowUpdated` to an `Outer` patch of that row. The full example is in [Server-rendered live lists](/realtime#server-rendered-live-lists).

## Realtime

For an audit feed of every insert, update and delete, rather than query results, `SubscribeAsync` opens a raw change stream ([Raw change streams](/realtime#raw-change-streams)) and returns a `CollectionSubscription<T>`. `ReadAllAsync` yields typed change events and reconnects with `Last-Event-ID`.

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

| `SubscribeOptions` | Default | Purpose |
| --- | --- | --- |
| `LastEventId` | | Resume after this event id. Not on the project stream |
| `AfterSeq` | | Replay changes after this sequence. Not on the project stream |
| `Events` | all | Only these event types, such as `[ChangeEventTypes.Insert]` |
| `DocumentId` | | Only changes to this document |
| `Reconnect` | `true` | Reconnect after a dropped stream, and retry transient failures on the first connect |
| `ReconnectDelay` | 1 s | Base backoff delay, doubled per attempt up to 30 s |
| `MaxReconnectAttempts` | 10 | Attempts before giving up |
| `IdleTimeout` | 60 s | Reconnect when nothing, not even a heartbeat, arrives for this long |

`change.Raw` is the untyped `CollectionChangeEvent` with `EventId`, `Seq`, `Hlc`, `OpId`, `OriginNode`, `Database`, `Collection` and `Timestamp`. Event ids in both the `{seq}:{hlc}` and the `v2` `{nodeId}:{restoreEpoch}:{seq}:{hlc}` formats resume correctly. SSE frames without a `data:` line are skipped.

If a payload does not deserialize into `T`, the event is still yielded with `Document` set to `null` and `change.DeserializationError` holding the reason; `subscription.DeserializationError` keeps the latest one. `End` is a `SubscriptionEnd` union: `SubscriptionClosed` with a reason such as `overflow`, `cancelled`, or the server's reason from a `revoked` or `closed` event (`credentials_revoked`, `api_key_revoked`, `project_deleted`, `database_deleted`), or the `ApiFailure` that stopped the stream, including the `TransportFailure` from the last dropped connection when `Reconnect` is off or attempts run out. A server `shutdown` event triggers a reconnect.

### Database and project streams

`db.SubscribeAsync(options)` streams every collection in a database, and `client.Projects.SubscribeAsync(projectId, options)` every database in a project. Both return a `SubscribeChangesOutcome` holding an untyped `ChangeSubscription`:

```csharp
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
```

The project stream is live only, so `AfterSeq` and `LastEventId` do not apply. See [Realtime](/realtime).

## Files

```csharp
var files = client.Files();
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

### Caching, ranges and HEAD

```csharp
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
```

| Option | Effect |
| --- | --- |
| `UploadOptions.CreateOnly` | Sends `If-None-Match: *`. An existing key fails with `412 precondition_failed` |
| `DownloadOptions.IfNoneMatch` | Returns a `DownloadedObject` with `NotModified = true` and no content on `304` |
| `DownloadOptions.Range` | Byte range, built with `DownloadOptions.ByteRange(from, to)`. Returns `IsPartial` and `ContentRange` on `206` |
| `DownloadOptions.Inline` | Adds `?disposition=inline`. Only honoured for safe media types |

`DownloadedObject` exposes `ETag`, `LastModified`, `ContentLength`, `ContentType`, `Sha256` and `FileName` from the response headers. `HeadObjectAsync(bucket, key, ifNoneMatch)` returns an `ObjectHead` without downloading the body. See [Download](/files#download).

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

`Tier` is `StorageTiers.Hot` or `StorageTiers.Cold`. Cold databases hydrate transparently on the next request. `db.HydrateAsync()` warms one up ahead of traffic and returns a `HydrateDatabaseResponse` with `Hydrated = false` when it was already hot. See [Hydrate](/operations#hydrate).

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

Console.WriteLine(await session.Billing.GetAccountUsageAsync() switch
{
    AccountUsage account => $"{account.EffectivePlanSlug} ({account.SubscriptionStatus}): {account.StorageBytes}/{account.Limits.MaxStorageBytes} bytes",
    ApiFailure failure => failure.Code,
});
```

`GetAccountUsageAsync` (`GET /billing/usage`, session token only) sums every project the user owns and reports the effective plan's limits. A request over a quota fails with `PlanLimitExceeded` (`402 plan_limit_exceeded`). See [Quotas](/auth-and-billing#quotas).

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
```

`CreatedWebhookResponse.Secret` and `RotatedWebhookSecret.Secret` (`whsec_...`) are returned once. During the 24 hour grace period after a rotation, deliveries carry a signature for both secrets. `TestAsync` delivers a ping synchronously and returns the finished `WebhookDeliveryInfo`. See [Webhooks](/webhooks).

### Verify signatures

```csharp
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
```

`WebhookSignature.Verify(secret, signatureHeader, payload, tolerance, now)` computes HMAC-SHA256 over `{t}.{payload}`, accepts any matching `v1=` value, and rejects timestamps outside `tolerance` (`WebhookSignature.DefaultTolerance`, 5 minutes). It returns a `WebhookSignatureOutcome` union: `WebhookSignatureVerified(Timestamp, MatchedSignatureIndex)` or `WebhookSignatureRejected(Reason, Message)`, where `Reason` is one of the `WebhookSignatureRejections` constants (`missing_header`, `malformed_header`, `timestamp_out_of_tolerance`, `signature_mismatch`, `missing_secret`). An overload takes a `TimeProvider` for tests, and `WebhookSignature.IsValid(...)` returns a plain `bool`. Verify the raw body bytes, before any JSON parsing.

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

`Discovery` also offers `GetHealthAsync`, `GetReadinessAsync`, `ListRegionsAsync`, `GetOpenIdConfigurationAsync` and `GetJwksAsync`. `DiscoveryResponse.Capabilities` reports which optional features the node has enabled.

| Method | Route |
| --- | --- |
| `OAuthClients.UpdateAsync(projectId, clientId, new UpdateOAuthClientRequest(Name, RedirectUris))` | `PATCH /projects/{projectId}/oauth/clients/{clientId}` |
| `OAuthClients.RotateSecretAsync(projectId, clientId)` | `POST .../oauth/clients/{clientId}/rotate-secret`. Confidential clients only |
| `OAuthClients.ExchangeCodeAsync(clientId, code, redirectUri, codeVerifier, clientSecret)` | `POST /oauth/token` with `grant_type=authorization_code` |
| `OAuthClients.RefreshTokenAsync(clientId, refreshToken, clientSecret, scope)` | `POST /oauth/token` with `grant_type=refresh_token` |
| `OAuthClients.RevokeTokenAsync(clientId, token, clientSecret, tokenTypeHint)` | `POST /oauth/revoke` |
| `OAuthClients.GetUserInfoAsync(accessToken)` | `GET /oauth/userinfo`. Uses the client's token when `accessToken` is `null` |

```csharp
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
```

See [OAuth / OIDC](/auth-and-billing#oauth-oidc).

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
