using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public static class LandingSnippets
{
    private const string UrlToken = "__TERRASCALE_URL__";

    private const string DotnetTemplate = """
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(
            new Uri(Environment.GetEnvironmentVariable("TS_URL") ?? "__TERRASCALE_URL__"),
            Environment.GetEnvironmentVariable("TS_KEY"));

        var db = client.Database("main");

        var schema = new CollectionSchemaBuilder()
            .Hybrid()
            .Ref("customer_id", "customers", OnDeleteAction.Cascade, required: true)
            .Text("status", required: true)
            .Real("total_amount", required: true)
            .Relation("customer", "customers", "customer_id");

        _ = await db.CreateCollectionAsync("orders", schema);

        var page = await db.Collection("orders").Query()
            .Where("status", "open")
            .Where(Filter.Gte("total_amount", 100))
            .Include("customer")
            .SortByDesc("total_amount")
            .Limit(25)
            .RunAsync();

        Console.WriteLine(page switch
        {
            QueryResponse result => $"{result.Total} open orders over $100",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        await using var live = db.Live();
        using var board = live.Query("orders", q => q.Where("status", "open").Include("customer"));

        await foreach (var change in board.ChangesAsync())
        {
            Console.WriteLine(change switch
            {
                LiveReset reset => $"{reset.Result.Items.Count} open orders",
                LiveDelta delta => $"{delta.Ops.Count} live changes",
                LiveFailed failed => failed.Error.Message,
            });
        }
        """;

    private const string TypeScriptTemplate = """
        import { createClient, defineCollection, field as f } from "@terrascale/sdk";

        const client = createClient({
          url: process.env.TS_URL ?? "__TERRASCALE_URL__",
          apiKey: process.env.TS_KEY ?? null,
        });

        const db = client.db("main");

        const orders = defineCollection({
          name: "orders",
          mode: "hybrid",
          fields: {
            customer_id: f.ref("customers", { required: true, onDelete: "cascade" }),
            status: f.text({ required: true }),
            total_amount: f.real({ required: true }),
          },
          relations: {
            customer: { targetCollection: "customers", localField: "customer_id" },
          },
        });

        await db.createCollection(orders);

        const col = db.collection(orders);
        const page = await col.query()
          .where({ status: "open", total_amount: { gte: 100 } })
          .include("customer")
          .sort("total_amount", "desc")
          .limit(25)
          .run();

        if (page.ok) {
          console.log(page.data.total, "open orders over $100");
        } else {
          console.error(page.error.code, page.error.message);
        }

        const board = col.live({ where: { status: "open" }, include: ["customer"] });
        board.subscribe(() => console.log(board.get().items.length, "open orders"));
        """;

    private const string GoTemplate = """
        package main

        import (
            "context"
            "fmt"
            "os"

            terrascale "github.com/TerraScale/terrascale/sdk/go"
        )

        type Order struct {
            CustomerID  string  `json:"customer_id"`
            Status      string  `json:"status"`
            TotalAmount float64 `json:"total_amount"`
        }

        func main() {
            ctx := context.Background()
            client, err := terrascale.NewClient(terrascale.ClientOptions{
                URL:    "__TERRASCALE_URL__",
                APIKey: os.Getenv("TS_KEY"),
            })
            if err != nil {
                panic(err)
            }

            db := client.DB("main")
            def := terrascale.DefineCollection("orders", terrascale.ModeHybrid).
                Field("customer_id", terrascale.Ref("customers").OnDelete(terrascale.OnDeleteCascade).Required()).
                Field("status", terrascale.Text().Required()).
                Field("total_amount", terrascale.Real().Required()).
                Relation("customer", terrascale.RelationSpec{TargetCollection: "customers", LocalField: "customer_id"})

            orders := terrascale.CollectionFromDef[Order](db, def)
            _, _ = orders.Create(ctx)

            page, err := orders.Query().
                WhereEq("status", "open").
                WhereGte("total_amount", 100).
                Include("customer", nil).
                Sort("total_amount", terrascale.Desc).
                Limit(25).
                Run(ctx)
            if err != nil {
                if sdkErr, ok := terrascale.AsSdkError(err); ok {
                    fmt.Println(sdkErr.Code, sdkErr.Message)
                }
                return
            }

            fmt.Printf("%d open orders over $100\n", page.Total)
        }
        """;

    private const string RustTemplate = """
        use serde::{Deserialize, Serialize};
        use terrascale_sdk::*;

        #[derive(Debug, Clone, Default, Serialize, Deserialize)]
        struct Order {
            customer_id: String,
            status: String,
            total_amount: f64,
        }

        #[tokio::main]
        async fn main() -> Result<(), Box<dyn std::error::Error>> {
            let client = TerraScaleClient::new(
                ClientOptions::new("__TERRASCALE_URL__")
                    .api_key(std::env::var("TS_KEY")?),
            )?;

            let db = client.db("main");
            let schema = CollectionSchema::new("orders", CollectionMode::Hybrid)
                .field("customer_id", FieldSpec::reference("customers").on_delete(OnDeleteAction::Cascade).required())
                .field("status", FieldSpec::text().required())
                .field("total_amount", FieldSpec::real().required())
                .relation("customer", RelationSpec::new("customers", "customer_id"));

            let _ = db.create_collection(&schema, None).await;

            let orders = db.collection::<Order>("orders");
            let page = orders.query()
                .where_eq("status", "open")
                .where_gte("total_amount", 100)
                .include_relation("customer")
                .sort("total_amount", SortDirection::Desc)
                .limit(25)
                .run(None)
                .await?;

            println!("{} open orders over $100", page.total);

            let session = db.live(LiveSessionOptions::default());
            let mut board = session.query::<Order>("orders", LiveQueryOptions {
                filter: Some(Filter::eq("status", "open")),
                limit: Some(25),
                ..LiveQueryOptions::default()
            });

            if let Some(snapshot) = board.changed().await {
                println!("{} live open orders", snapshot.len());
            }

            Ok(())
        }
        """;

    public static string Dotnet(Uri publicUri) => Render(DotnetTemplate, publicUri);

    public static string TypeScript(Uri publicUri) => Render(TypeScriptTemplate, publicUri);

    public static string Go(Uri publicUri) => Render(GoTemplate, publicUri);

    public static string Rust(Uri publicUri) => Render(RustTemplate, publicUri);

    public static IReadOnlyList<DocsCodeTab> AllTabs(Uri publicUri) =>
    [
        new(".NET", "C#", Dotnet(publicUri)),
        new("TypeScript", "TypeScript", TypeScript(publicUri)),
        new("Go", "Go", Go(publicUri)),
        new("Rust", "Rust", Rust(publicUri)),
    ];

    private static string Render(string template, Uri publicUri)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        return template.Replace(UrlToken, publicUri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
    }
}
