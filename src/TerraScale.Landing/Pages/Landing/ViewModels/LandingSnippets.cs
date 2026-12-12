namespace TerraScale.Landing.Pages.Landing.ViewModels;

public static class LandingSnippets
{
    private const string UrlToken = "__TERRASCALE_URL__";

    private const string DotnetTemplate = """
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(
            new Uri(Environment.GetEnvironmentVariable("TS_URL") ?? "__TERRASCALE_URL__"),
            Environment.GetEnvironmentVariable("TS_KEY"));

        Console.WriteLine(await client.Databases.CreateAsync("main") switch
        {
            DatabaseInfo database => $"created database {database.Name}",
            ApiFailure { StatusCode: 409 } => "database main already exists",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        });

        var db = client.Database("main");

        CreateCollectionOutcome[] created =
        [
            await db.CreateCollectionAsync("customers", new CollectionSchemaBuilder()
                .Schema()
                .Text("full_name", required: true)
                .Text("email_address", required: true, unique: true)),
            await db.CreateCollectionAsync("orders", new CollectionSchemaBuilder()
                .Hybrid()
                .Ref("customer_id", "customers", OnDeleteAction.Cascade, required: true)
                .Text("status", required: true)
                .Real("total_amount", required: true)
                .Relation("customer", "customers", "customer_id")),
            await db.CreateCollectionAsync("events", new CollectionSchemaBuilder().Schemaless()),
        ];

        foreach (var outcome in created)
        {
            Console.WriteLine(outcome switch
            {
                CollectionDefinition collection => $"{collection.Name} ready ({collection.Mode})",
                ApiFailure failure => $"{failure.Code}: {failure.Message}",
            });
        }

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

        const database = await client.databases.create("main");
        if (!database.ok && database.error.status !== 409) {
          throw new Error(`${database.error.code}: ${database.error.message}`);
        }
        const db = client.db("main");

        const customers = defineCollection({
          name: "customers",
          mode: "schema",
          fields: {
            full_name: f.text({ required: true }),
            email_address: f.text({ required: true, unique: true }),
          },
        });

        const orders = defineCollection({
          name: "orders",
          mode: "hybrid",
          fields: {
            customer_id: f.ref("customers", { required: true, onDelete: "cascade" }),
            status: f.text({ required: true }),
            total_amount: f.real({ required: true }),
          },
          relations: { customer: { targetCollection: "customers", localField: "customer_id" } },
        });

        for (const definition of [customers, orders]) {
          const result = await db.createCollection(definition);
          if (!result.ok && result.error.status !== 409) {
            throw new Error(`${definition.name}: ${result.error.code} ${result.error.message}`);
          }
        }

        const people = await db.collection(customers).bulkInsert([
          { id: "cus_91", full_name: "Ada Lovelace", email_address: "ada@example.com" },
          { id: "cus_42", full_name: "Grace Hopper", email_address: "grace@example.com" },
        ]);
        if (!people.ok && people.error.status !== 409) {
          throw new Error(`${people.error.code}: ${people.error.message}`);
        }

        const col = db.collection(orders);
        const seeded = await col.bulkInsert([
          { customer_id: "cus_91", status: "open", total_amount: 249 },
          { customer_id: "cus_42", status: "open", total_amount: 120 },
        ]);
        if (!seeded.ok) {
          throw new Error(`${seeded.error.code}: ${seeded.error.message}`);
        }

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

    public static string Dotnet(Uri publicUri) => Render(DotnetTemplate, publicUri);

    public static string TypeScript(Uri publicUri) => Render(TypeScriptTemplate, publicUri);

    private static string Render(string template, Uri publicUri)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        return template.Replace(UrlToken, publicUri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
    }
}
