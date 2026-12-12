using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class QuickstartSdkSnippets
{
    public const string Environment = """
        export TS_URL=https://terrascale.tech
        export TS_KEY=ts_key_...
        """;

    public static readonly DocsCodeTab[] Install =
    [
        new(".NET", "Shell", """
            git clone https://github.com/TerraScale/terrascale
            dotnet pack terrascale/sdk/dotnet/TerraScale.Sdk/TerraScale.Sdk.csproj -c Release -o terrascale-packages
            dotnet new console -o hello-terrascale
            cd hello-terrascale
            dotnet add package TerraScale.Sdk --version 0.1.0 --source ../terrascale-packages
            """),
        new("TypeScript", "Shell", """
            git clone https://github.com/TerraScale/terrascale
            (cd terrascale/sdk/ts && npm ci && npm pack)
            mkdir hello-terrascale
            cd hello-terrascale
            npm init -y
            npm install ../terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz
            """),
        new("Go", "Shell", """
            mkdir hello-terrascale
            cd hello-terrascale
            go mod init hello-terrascale
            go get github.com/TerraScale/terrascale/sdk/go@main
            """),
        new("Rust", "Shell", """
            cargo new hello-terrascale
            cd hello-terrascale
            cargo add terrascale-sdk --git https://github.com/TerraScale/terrascale
            cargo add tokio --features rt-multi-thread,macros
            cargo add serde_json
            """),
    ];

    public static readonly DocsCodeTab[] Program =
    [
        new(".NET · Program.cs", "C#", """
            using System.Text.Json.Nodes;
            using TerraScale.Sdk;

            using var client = new TerraScaleClient(
                new Uri(Environment.GetEnvironmentVariable("TS_URL") ?? "https://terrascale.tech"),
                Environment.GetEnvironmentVariable("TS_KEY"));

            var databaseReady = await client.Databases.CreateAsync("main") switch
            {
                DatabaseInfo => true,
                ApiFailure { Code: ApiErrorCodes.Conflict } => true,
                ApiFailure failure => Report(failure),
            };
            if (!databaseReady) return 1;

            var db = client.Database("main");
            var collectionReady = await db.CreateCollectionAsync("posts", new CollectionSchemaBuilder()
                .Hybrid()
                .Text("title", required: true, searchable: true)
                .Whole("views")) switch
            {
                CollectionDefinition => true,
                ApiFailure { Code: ApiErrorCodes.CollectionExists } => true,
                ApiFailure failure => Report(failure),
            };
            if (!collectionReady) return 1;

            var posts = db.Collection("posts");
            var inserted = await posts.InsertAsync(new JsonObject { ["title"] = "Hello TerraScale", ["views"] = 42 }) switch
            {
                StoredDocument => true,
                ApiFailure failure => Report(failure),
            };
            if (!inserted) return 1;

            return await posts.Query()
                .Where(Filter.Gte("views", 10))
                .SortByDesc("views")
                .Limit(10)
                .RunAsync() switch
            {
                QueryResponse page => Show(page),
                ApiFailure failure => Report(failure),
            } ? 0 : 1;

            static bool Show(QueryResponse page)
            {
                Console.WriteLine($"{page.Total} popular posts: {string.Join(", ", page.Items.Select(static post => post.Data["title"]))}");
                return true;
            }

            static bool Report(ApiFailure failure)
            {
                Console.Error.WriteLine($"{failure.Code}: {failure.Message}");
                return false;
            }
            """),
        new("TypeScript · main.mjs", "TypeScript", """
            import { createClient, defineCollection, field } from '@terrascale/sdk'

            const ts = createClient({
              url: process.env.TS_URL ?? 'https://terrascale.tech',
              apiKey: process.env.TS_KEY ?? null,
            })

            const database = await ts.databases.create('main')
            if (!database.ok && database.error.code !== 'conflict') {
              throw new Error(`${database.error.code}: ${database.error.message}`)
            }

            const db = ts.db('main')
            const posts = defineCollection({
              name: 'posts',
              mode: 'hybrid',
              fields: {
                title: field.text({ required: true, searchable: true }),
                views: field.whole(),
              },
            })
            const collection = await db.createCollection(posts)
            if (!collection.ok && collection.error.code !== 'collection_exists') {
              throw new Error(`${collection.error.code}: ${collection.error.message}`)
            }

            const inserted = await db.collection(posts).insert({ title: 'Hello TerraScale', views: 42 })
            if (!inserted.ok) {
              throw new Error(`${inserted.error.code}: ${inserted.error.message}`)
            }
            console.log('inserted', inserted.data.id)

            const popular = await db.collection(posts).query()
              .where({ views: { gte: 10 } })
              .sort('views', 'desc')
              .limit(10)
              .run()
            if (!popular.ok) {
              throw new Error(`${popular.error.code}: ${popular.error.message}`)
            }
            console.log(popular.data.total, 'popular posts:', popular.data.items.map((post) => post.data.title).join(', '))
            """),
        new("Go · main.go", "Go", """
            package main

            import (
                "context"
                "fmt"
                "log"
                "os"

                terrascale "github.com/TerraScale/terrascale/sdk/go"
            )

            type Post struct {
                Title string `json:"title"`
                Views int64  `json:"views"`
            }

            func main() {
                url := os.Getenv("TS_URL")
                if url == "" {
                    url = "https://terrascale.tech"
                }
                client, err := terrascale.NewClient(terrascale.ClientOptions{URL: url, APIKey: os.Getenv("TS_KEY")})
                if err != nil {
                    log.Fatal(err)
                }
                ctx := context.Background()

                if _, err := client.Databases().Create(ctx, "main"); err != nil && terrascale.ErrorCode(err) != terrascale.CodeConflict {
                    log.Fatal(err)
                }

                db := client.DB("main")
                postsDef := terrascale.DefineCollection("posts", terrascale.ModeHybrid).
                    Field("title", terrascale.Text().Required().Searchable()).
                    Field("views", terrascale.Whole())
                if _, err := db.CreateCollectionDef(ctx, postsDef); err != nil && terrascale.ErrorCode(err) != terrascale.CodeCollectionExists {
                    log.Fatal(err)
                }

                posts := terrascale.CollectionFromDef[Post](db, postsDef)
                created, err := posts.Insert(ctx, Post{Title: "Hello TerraScale", Views: 42})
                if err != nil {
                    log.Fatal(err)
                }
                fmt.Println("inserted", created.ID)

                popular, err := posts.Query().
                    WhereGte("views", 10).
                    Sort("views", terrascale.Desc).
                    Limit(10).
                    Run(ctx)
                if err != nil {
                    log.Fatal(err)
                }
                for _, post := range popular.Items {
                    fmt.Println(post.Data.Title, post.Data.Views)
                }
            }
            """),
        new("Rust · src/main.rs", "Rust", """
            use serde_json::{json, Value};
            use terrascale_sdk::{
                ClientOptions, CollectionMode, CollectionSchema, FieldSpec, SdkResult, SortDirection,
                TerraScaleClient,
            };

            #[tokio::main]
            async fn main() -> SdkResult<()> {
                let url = std::env::var("TS_URL").unwrap_or_else(|_| "https://terrascale.tech".into());
                let key = std::env::var("TS_KEY").unwrap_or_default();
                let client = TerraScaleClient::new(ClientOptions::new(url).api_key(key))?;

                match client.databases().create("main", None).await {
                    Ok(_) => {}
                    Err(error) if error.code == "conflict" => {}
                    Err(error) => return Err(error),
                }

                let db = client.db("main");
                let schema = CollectionSchema::new("posts", CollectionMode::Hybrid)
                    .field("title", FieldSpec::text().required().searchable())
                    .field("views", FieldSpec::whole());
                match db.create_collection(&schema, None).await {
                    Ok(_) => {}
                    Err(error) if error.code == "collection_exists" => {}
                    Err(error) => return Err(error),
                }

                let posts = db.collection::<Value>("posts");
                let created = posts.insert(&json!({ "title": "Hello TerraScale", "views": 42 }), None).await?;
                println!("inserted {}", created.id);

                let popular = posts
                    .query()
                    .where_gte("views", 10)
                    .sort("views", SortDirection::Desc)
                    .limit(10)
                    .run(None)
                    .await?;
                for post in popular.items {
                    println!("{} {}", post.data["title"], post.data["views"]);
                }
                Ok(())
            }
            """),
    ];

    public static readonly DocsCodeTab[] Run =
    [
        new(".NET", "Shell", """
            dotnet run
            """),
        new("TypeScript", "Shell", """
            node main.mjs
            """),
        new("Go", "Shell", """
            go run .
            """),
        new("Rust", "Shell", """
            cargo run
            """),
    ];
}
