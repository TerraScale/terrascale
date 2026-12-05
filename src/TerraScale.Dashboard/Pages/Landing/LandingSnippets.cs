namespace TerraScale.Dashboard.Pages.Landing;

public static class LandingSnippets
{
    private const string UrlToken = "__TERRASCALE_URL__";

    private const string DotnetTemplate = """
        using TerraScale.Sdk;

        using var client = new TerraScaleClient(
            new Uri("__TERRASCALE_URL__"),
            Environment.GetEnvironmentVariable("TERRASCALE_API_KEY"));

        var db = client.Database("prj_7Hq2", "main");

        CreateCollectionOutcome[] created =
        [
            await db.CreateCollectionAsync("customers", new CollectionSchemaBuilder()
                .Schema()
                .Text("full_name", required: true)
                .Text("email_address", required: true, unique: true)),
            await db.CreateCollectionAsync("orders", new CollectionSchemaBuilder()
                .Hybrid()
                .Whole("order_number", required: true, unique: true)
                .Ref("customer_id", "customers", OnDeleteAction.Cascade, required: true)
                .Real("total_amount", required: true)
                .Relation("customer", "customers", "customer_id")
                .Index("by_customer", "customer_id")),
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
            .Where(Filter.Gte("total_amount", 100))
            .Include("customer")
            .SortByDesc("total_amount")
            .Limit(25)
            .RunAsync();

        var summary = page switch
        {
            QueryResponse result => $"{result.Total} orders over $100",
            ApiFailure failure => $"{failure.Code}: {failure.Message}",
        };
        """;

    private const string TypeScriptTemplate = """
        import { createClient, defineCollection, field as f } from "@terrascale/sdk";

        const client = createClient({
          url: "__TERRASCALE_URL__",
          apiKey: process.env.TERRASCALE_API_KEY,
        });
        const db = client.db("prj_7Hq2", "main");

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
            order_number: f.whole({ required: true, unique: true }),
            customer_id: f.ref("customers", { required: true, onDelete: "cascade" }),
            total_amount: f.real({ required: true }),
          },
          relations: { customer: { targetCollection: "customers", localField: "customer_id" } },
          indexes: [{ name: "by_customer", fields: ["customer_id"] }],
        });

        const events = defineCollection({ name: "events", mode: "schemaless" });

        for (const definition of [customers, orders, events]) {
          const result = await db.createCollection(definition);
          if (!result.ok) {
            throw new Error(`${definition.name}: ${result.error.code} ${result.error.message}`);
          }
        }

        const created = await db.collection(orders).insert({
          order_number: 1042,
          customer_id: "cus_91",
          total_amount: 249,
        });

        if (created.ok) {
          console.log("stored", created.data.id);
        } else {
          console.error(created.error.code, created.error.message);
        }
        """;

    public static string Dotnet(Uri publicUri) => Render(DotnetTemplate, publicUri);

    public static string TypeScript(Uri publicUri) => Render(TypeScriptTemplate, publicUri);

    private static string Render(string template, Uri publicUri)
    {
        ArgumentNullException.ThrowIfNull(publicUri);
        return template.Replace(UrlToken, publicUri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
    }
}
