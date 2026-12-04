# .NET SDK

`TerraScale.Sdk` is the typed .NET client for TerraScale. It targets .NET 11 and maps one-to-one onto the [HTTP API](/querying).

## Install

```sh
dotnet add package TerraScale.Sdk
```

## Connect

```csharp
using TerraScale.Sdk;

var client = new TerraScaleClient(new TerraScaleOptions
{
    BaseUrl = new Uri("https://terrascale.tech"),
    ApiKey = Environment.GetEnvironmentVariable("TS_KEY"),
});
```

`ApiKey` accepts a project API key (`ts_key_...`) or a session token (`ts_sess_...`). For a local binary, set `BaseUrl` to `http://127.0.0.1:8080`.

Register the client once with dependency injection:

```csharp
builder.Services.AddTerraScale(options =>
{
    options.BaseUrl = new Uri("https://terrascale.tech");
    options.ApiKey = builder.Configuration["TerraScale:ApiKey"];
});
```

## Projects, databases and collections

```csharp
var project = await client.Projects.CreateAsync("blog");
var key = await client.Projects.CreateApiKeyAsync(project.Id, "backend");
Console.WriteLine(key.Secret);

var db = client.Project(project.Id).Database("main");
await client.Project(project.Id).Databases.CreateAsync("main");

await db.Collections.CreateAsync(new CreateCollectionRequest(
    Name: "authors",
    Mode: CollectionMode.Schema,
    Fields:
    [
        new FieldDefinition("name", FieldType.Text, Required: true),
        new FieldDefinition("email", FieldType.Text, Required: true, Unique: true),
    ]));

await db.Collections.CreateAsync(new CreateCollectionRequest(
    Name: "posts",
    Mode: CollectionMode.Hybrid,
    Fields:
    [
        new FieldDefinition("title", FieldType.Text, Required: true),
        new FieldDefinition("views", FieldType.Whole, DefaultValue: "0"),
        new FieldDefinition("published", FieldType.Bool),
        new FieldDefinition("author_id", FieldType.Ref, Required: true, RefCollection: "authors", OnDelete: OnDeleteAction.Cascade),
    ],
    Indexes: [new IndexDefinition("by_author_views", ["author_id", "views"])]));

await db.Collections.AddFieldAsync("posts", new FieldDefinition("category", FieldType.Text, Searchable: true));
await db.Collections.CreateIndexAsync("posts", new CreateIndexRequest("by_category", ["category"]));
```

## Typed documents

Define plain records. Property names are serialized in camelCase, so use `JsonPropertyName` for snake_case fields.

```csharp
using System.Text.Json.Serialization;

public sealed record Author(string Name, string Email);

public sealed record Post(
    string Title,
    long Views,
    bool Published,
    [property: JsonPropertyName("author_id")] string AuthorId);
```

## CRUD

```csharp
var authors = db.Collection<Author>("authors");
var posts = db.Collection<Post>("posts");

var ada = await authors.CreateAsync(new Author("Ada", "ada@example.com"));

var post = await posts.CreateAsync(new Post("Hello TerraScale", 0, true, ada.Id));

var loaded = await posts.GetAsync(post.Id);
Console.WriteLine(loaded.Data.Title);

var updated = await posts.UpdateAsync(post.Id, new { views = 42 });

await posts.UpsertAsync("welcome", new Post("Welcome", 0, false, ada.Id));

await posts.DeleteAsync("welcome");
```

Every call returns `Document<T>` with `Id`, `CreatedAt`, `UpdatedAt` and `Data`.

## Typed queries

```csharp
var page = await posts.QueryAsync(q => q
    .Where(Filter.And(
        Filter.Eq("published", true),
        Filter.Gte("views", 10),
        Filter.Not(Filter.Contains("title", "draft"))))
    .OrderByDescending("views")
    .ThenBy("title")
    .Select("title", "views")
    .Skip(0)
    .Take(20));

Console.WriteLine($"{page.Items.Count} of {page.Total}");

foreach (var item in page.Items)
{
    Console.WriteLine($"{item.Id} {item.Data.Title} {item.Data.Views}");
}
```

`Filter` covers every operator: `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `In`, `Contains`, `StartsWith`, `EndsWith`, `IsNull`, `And`, `Or`, `Not` and `Relation`.

```csharp
var tagged = Filter.In("meta.channel", ["web", "mobile"]);
var unrated = Filter.IsNull("rating");
var prolific = Filter.Relation("posts", Filter.Gt("views", 1000));
```

## Include relations

```csharp
var withAuthor = await posts.QueryAsync(q => q
    .Where(Filter.Eq("published", true))
    .Include("author")
    .Take(10));

foreach (var item in withAuthor.Items)
{
    var author = item.Related<Author>("author");
    Console.WriteLine($"{item.Data.Title} by {author?.Data.Name}");
}

var authorsWithPosts = await authors.QueryAsync(q => q
    .Where(Filter.Relation("posts", Filter.Gt("views", 1000)))
    .Include("posts", inc => inc
        .As("latest_posts")
        .Where(Filter.Eq("published", true))
        .OrderByDescending("createdAt")
        .Take(5)
        .Include("comments", nested => nested.Take(3))));

var single = await posts.GetAsync(post.Id, include: ["author", "comments"]);
```

## Aggregations

```csharp
var stats = await posts.AggregateAsync(a => a
    .Where(Filter.Eq("published", true))
    .GroupBy("author_id")
    .Count("posts")
    .Sum("total_views", "views")
    .Avg("avg_rating", "rating")
    .Min("first_post", "createdAt")
    .Max("best_rating", "rating"));

foreach (var row in stats.Rows)
{
    Console.WriteLine($"{row["author_id"]}: {row["posts"]} posts, {row["total_views"]} views");
}
```

## Full-text search

```csharp
var hits = await posts.SearchAsync("hybrid sqlite", limit: 20);

foreach (var hit in hits.Items)
{
    Console.WriteLine(hit.Data.Title);
}
```

## ACID transactions

```csharp
var result = await db.TransactionAsync(tx => tx
    .Create("authors", new Author("Grace", "grace@example.com"), id: "grace")
    .Create("posts", new Post("Compilers", 0, true, "grace"))
    .Update("posts", post.Id, new { views = 1001 })
    .Upsert("authors", "ada", new Author("Ada Lovelace", "ada@example.com"))
    .Delete("comments", "01JFCMT"));

Console.WriteLine(result.Results.Count);
```

All operations commit together. Any failure rolls everything back and throws `TerraScaleException`:

```csharp
try
{
    await db.TransactionAsync(tx => tx
        .Create("posts", new Post("Orphan", 0, false, "missing-author")));
}
catch (TerraScaleException ex) when (ex.Code == "foreign_key_violation")
{
    Console.WriteLine($"{ex.StatusCode}: {ex.Message}");
}
```

`TerraScaleException` exposes `StatusCode` and the API `Code` (`validation_error`, `unique_violation`, `foreign_key_violation`, `document_not_found` and so on).

## Files

```csharp
var files = client.Project(project.Id).Files;

await files.CreateBucketAsync("avatars");

await using var upload = File.OpenRead("ada.png");
var info = await files.PutAsync("avatars", "users/ada.png", upload, contentType: "image/png");
Console.WriteLine($"{info.SizeBytes} bytes, sha256 {info.Sha256}");

await using var download = await files.GetAsync("avatars", "users/ada.png");
await using var target = File.Create("ada-copy.png");
await download.CopyToAsync(target);

var listing = await files.ListAsync("avatars", prefix: "users/");
foreach (var obj in listing.Items)
{
    Console.WriteLine($"{obj.Key} {obj.ContentType} {obj.SizeBytes}");
}

await files.DeleteAsync("avatars", "users/ada.png");
```

See [Files](/files) for key rules and integrity checks.
