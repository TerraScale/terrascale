namespace TerraScale.Dashboard.Runtime;

public static class QuickConnectSnippets
{
    public const string KeyPlaceholder = "YOUR_API_KEY";

    public static IReadOnlyList<DocsCodeTab> For(
        Uri publicUri,
        string projectId,
        string? apiKey = null,
        string? databaseName = null,
        string? collectionName = null)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        ArgumentNullException.ThrowIfNull(projectId);
        var url = publicUri.GetLeftPart(UriPartial.Authority);
        var key = apiKey is { Length: > 0 } secret ? secret : KeyPlaceholder;
        if (!string.IsNullOrWhiteSpace(databaseName) || !string.IsNullOrWhiteSpace(collectionName))
        {
            var database = string.IsNullOrWhiteSpace(databaseName) ? "main" : databaseName;
            var collection = string.IsNullOrWhiteSpace(collectionName) ? "posts" : collectionName;
            return QueryTabs(url, projectId, key, database, collection);
        }

        return
        [
            new DocsCodeTab(".NET", "csharp", Dotnet(url, key)),
            new DocsCodeTab("TypeScript", "typescript", TypeScript(url, key)),
            new DocsCodeTab("Go", "go", Go(url, key)),
            new DocsCodeTab("Rust", "rust", Rust(url, key)),
            new DocsCodeTab("curl", "bash", Curl($"{url}/projects/{projectId}", key)),
        ];
    }

    private static IReadOnlyList<DocsCodeTab> QueryTabs(string url, string projectId, string key, string database, string collection) =>
    [
        new DocsCodeTab(".NET", "csharp", $$"""
            using TerraScale.Sdk;

            using var client = new TerraScaleClient(new Uri("{{url}}"), "{{key}}");
            var collection = client.Database("{{database}}").Collection("{{collection}}");
            Console.WriteLine(await collection.Query().Limit(10).RunAsync() switch
            {
                QueryResponse page => string.Join(", ", page.Items.Select(item => item.Id)),
                ApiFailure failure => $"{failure.Code}: {failure.Message}",
            });
            """),
        new DocsCodeTab("TypeScript", "typescript", $$"""
            import { createClient } from '@terrascale/sdk'

            const ts = createClient({ url: '{{url}}', apiKey: '{{key}}' })
            const collection = ts.db('{{database}}').collection('{{collection}}')
            const result = await collection.query().limit(10).run()
            console.log(result.ok ? result.data.items.map(item => item.id) : result.error.message)
            """),
        new DocsCodeTab("Go", "go", $$"""
            package main

            import (
                "context"
                "fmt"
                "log"

                terrascale "github.com/TerraScale/terrascale/sdk/go"
            )

            func main() {
                client, err := terrascale.NewClient(terrascale.ClientOptions{URL: "{{url}}", APIKey: "{{key}}"})
                if err != nil {
                    log.Fatal(err)
                }
                collection := client.DB("{{database}}").Collection("{{collection}}")
                page, err := collection.Query().Limit(10).Run(context.Background())
                if err != nil {
                    log.Fatal(err)
                }
                for _, item := range page.Items {
                    fmt.Println(item.ID)
                }
            }
            """),
        new DocsCodeTab("Rust", "rust", $$"""
            use serde_json::Value;
            use terrascale_sdk::{ClientOptions, SdkResult, TerraScaleClient};

            #[tokio::main]
            async fn main() -> SdkResult<()> {
                let client = TerraScaleClient::new(ClientOptions::new("{{url}}").api_key("{{key}}"))?;
                let collection = client.db("{{database}}").collection::<Value>("{{collection}}");
                let page = collection.query().limit(10).run(None).await?;
                for item in page.items {
                    println!("{}", item.id);
                }
                Ok(())
            }
            """),
        new DocsCodeTab("curl", "bash", $$"""
            curl -s -G "{{url}}/projects/{{projectId}}/databases/{{database}}/collections/{{collection}}/documents" \
              -H "Authorization: Bearer {{key}}" \
              --data-urlencode 'limit=10'
            """),
    ];

    private static string Dotnet(string url, string key) =>
        $$"""
        using System.Text.Json.Nodes;
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(new Uri("{{url}}"), "{{key}}");

        Console.WriteLine(await client.Databases.CreateAsync("main") switch
        {
            DatabaseInfo database => $"created database {database.Name}",
            ApiFailure { StatusCode: 409 } => "database main already exists",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        var db = client.Database("main");
        Console.WriteLine(await db.CreateCollectionAsync("posts", new CollectionSchemaBuilder()
            .Hybrid()
            .Text("title", required: true)
            .Whole("views")) switch
        {
            CollectionDefinition collection => $"created collection {collection.Name}",
            ApiFailure { StatusCode: 409 } => "collection posts already exists",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        var posts = db.Collection("posts");
        Console.WriteLine(await posts.InsertAsync(new JsonObject { ["title"] = "Hello TerraScale", ["views"] = 42 }) switch
        {
            StoredDocument document => $"inserted {document.Id}",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        Console.WriteLine(await posts.Query().Where(Filter.Gte("views", 10)).SortByDesc("views").Limit(10).RunAsync() switch
        {
            QueryResponse page => $"{page.Total} popular posts: {string.Join(", ", page.Items.Select(static post => post.Data["title"]))}",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });
        """;

    private static string TypeScript(string url, string key) =>
        $$"""
        import { createClient, defineCollection, field } from '@terrascale/sdk'

        const ts = createClient({ url: '{{url}}', apiKey: '{{key}}' })

        const database = await ts.databases.create('main')
        if (!database.ok && database.error.status !== 409) {
          throw new Error(`${database.error.code}: ${database.error.message}`)
        }

        const db = ts.db('main')
        const posts = defineCollection({
          name: 'posts',
          mode: 'hybrid',
          fields: { title: field.text({ required: true }), views: field.whole() },
        })
        const collection = await db.createCollection(posts)
        if (!collection.ok && collection.error.status !== 409) {
          throw new Error(`${collection.error.code}: ${collection.error.message}`)
        }

        const inserted = await db.collection(posts).insert({ title: 'Hello TerraScale', views: 42 })
        if (!inserted.ok) {
          throw new Error(`${inserted.error.code}: ${inserted.error.message}`)
        }

        const popular = await db.collection(posts).query().where({ views: { gte: 10 } }).sort('views', 'desc').limit(10).run()
        console.log(popular.ok ? popular.data.items.map((post) => post.data.title) : popular.error.message)
        """;

    private static string Go(string url, string key) =>
        $$"""
        package main

        import (
            "context"
            "fmt"
            "log"

            terrascale "github.com/TerraScale/terrascale/sdk/go"
        )

        type Post struct {
            Title string `json:"title"`
            Views int64  `json:"views"`
        }

        func main() {
            client, err := terrascale.NewClient(terrascale.ClientOptions{URL: "{{url}}", APIKey: "{{key}}"})
            if err != nil {
                log.Fatal(err)
            }
            ctx := context.Background()
            if _, err := client.Databases().Create(ctx, "main"); err != nil && !terrascale.IsConflict(err) {
                log.Fatal(err)
            }
            db := client.DB("main")
            postsDef := terrascale.DefineCollection("posts", terrascale.ModeHybrid).
                Field("title", terrascale.Text().Required()).
                Field("views", terrascale.Whole())
            if _, err := db.CreateCollectionDef(ctx, postsDef); err != nil && !terrascale.IsConflict(err) {
                log.Fatal(err)
            }
            posts := terrascale.CollectionFromDef[Post](db, postsDef)
            if _, err := posts.Insert(ctx, Post{Title: "Hello TerraScale", Views: 42}); err != nil {
                log.Fatal(err)
            }
            popular, err := posts.Query().WhereGte("views", 10).Sort("views", terrascale.Desc).Limit(10).Run(ctx)
            if err != nil {
                log.Fatal(err)
            }
            for _, post := range popular.Items {
                fmt.Println(post.Data.Title, post.Data.Views)
            }
        }
        """;

    private static string Rust(string url, string key) =>
        $$"""
        use serde_json::{json, Value};
        use terrascale_sdk::{
            ClientOptions, CollectionMode, CollectionSchema, ErrorCategory, FieldSpec, SdkResult, SortDirection,
            TerraScaleClient,
        };

        #[tokio::main]
        async fn main() -> SdkResult<()> {
            let client = TerraScaleClient::new(ClientOptions::new("{{url}}").api_key("{{key}}"))?;
            match client.databases().create("main", None).await {
                Ok(_) => {}
                Err(error) if error.category == ErrorCategory::Conflict => {}
                Err(error) => return Err(error),
            }
            let db = client.db("main");
            let schema = CollectionSchema::new("posts", CollectionMode::Hybrid)
                .field("title", FieldSpec::text().required())
                .field("views", FieldSpec::whole());
            match db.create_collection(&schema, None).await {
                Ok(_) => {}
                Err(error) if error.category == ErrorCategory::Conflict => {}
                Err(error) => return Err(error),
            }
            let posts = db.collection::<Value>("posts");
            posts.insert(&json!({ "title": "Hello TerraScale", "views": 42 }), None).await?;
            let popular = posts.query().where_gte("views", 10).sort("views", SortDirection::Desc).limit(10).run(None).await?;
            for post in popular.items {
                println!("{} {}", post.data["title"], post.data["views"]);
            }
            Ok(())
        }
        """;

    private static string Curl(string projectUrl, string key) =>
        $$$"""
        curl -s -X POST "{{{projectUrl}}}/databases" \
          -H "Authorization: Bearer {{{key}}}" \
          -H 'Content-Type: application/json' \
          -d '{"name":"main"}'

        curl -s -X POST "{{{projectUrl}}}/databases/main/collections" \
          -H "Authorization: Bearer {{{key}}}" \
          -H 'Content-Type: application/json' \
          -d '{"name":"posts","mode":"Hybrid","fields":[{"name":"title","type":"Text","required":true},{"name":"views","type":"Whole"}]}'

        curl -s -X POST "{{{projectUrl}}}/databases/main/collections/posts/documents" \
          -H "Authorization: Bearer {{{key}}}" \
          -H 'Content-Type: application/json' \
          -d '{"title":"Hello TerraScale","views":42}'

        curl -s -G "{{{projectUrl}}}/databases/main/collections/posts/documents" \
          -H "Authorization: Bearer {{{key}}}" \
          --data-urlencode 'where={"views":{"$gte":10}}' \
          --data-urlencode 'sort=-views'
        """;
}
