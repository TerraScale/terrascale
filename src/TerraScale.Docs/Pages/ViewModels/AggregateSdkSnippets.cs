using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class AggregateSdkSnippets
{
    public const string Python = """
        import os

        from terrascale import Filter, TerraScaleClient

        with TerraScaleClient("https://terrascale.tech", api_key=os.environ["TS_KEY"]) as client:
            movements = client.db("main").collection("movements")
            answer = movements.aggregate(
                where=Filter.in_groups(["location", "variant"], [["north", "red"], ["south", "blue"]]),
                group_by=["location", "variant"],
                metrics=[{"as": "quantity", "function": "Sum", "field": "quantity"}],
                explain=True,
                numbers="Text",
            )
            for row in answer.rows:
                print(row["location"], row["variant"], row["quantity"])
            print(answer.plan["summary"])
        """;

    public const string Kotlin = """
        import kotlinx.serialization.json.JsonPrimitive
        import tech.terrascale.sdk.AggregateFunction
        import tech.terrascale.sdk.AggregateMetric
        import tech.terrascale.sdk.AggregateNumbers
        import tech.terrascale.sdk.AggregateOptions
        import tech.terrascale.sdk.Filter
        import tech.terrascale.sdk.TerraScaleClient

        suspend fun listedTotals(apiKey: String) {
            TerraScaleClient(url = "https://terrascale.tech", token = apiKey).use { client ->
                val groups = listOf(
                    listOf(JsonPrimitive("north"), JsonPrimitive("red")),
                    listOf(JsonPrimitive("south"), JsonPrimitive("blue")),
                )
                val answer = client.db("main").collection("movements").aggregate(
                    AggregateOptions(
                        where = Filter.inGroups(listOf("location", "variant"), groups),
                        groupBy = listOf("location", "variant"),
                        metrics = listOf(AggregateMetric("quantity", AggregateFunction.SUM, "quantity")),
                        explain = true,
                        numbers = AggregateNumbers.TEXT,
                    ),
                )
                answer.rows.forEach { row -> println("${row["location"]} ${row["variant"]} ${row["quantity"]}") }
                println(answer.plan?.summary)
            }
        }
        """;

    public const string Swift = """
        import TerraScale

        func listedTotals(apiKey: String) async throws {
            let client = try TerraScaleClient(url: "https://terrascale.tech", token: apiKey)
            let answer = try await client.db("main").collection("movements").aggregate(
                options: AggregateOptions(
                    where: Filter.inGroups(["location", "variant"], [["north", "red"], ["south", "blue"]]),
                    groupBy: ["location", "variant"],
                    metrics: [AggregateMetric("quantity", .sum, field: "quantity")],
                    explain: true,
                    numbers: .text
                )
            )
            for row in answer.rows {
                print(row)
            }
            print(answer.plan?.summary ?? "")
        }
        """;

    public const string Dart = """
        import 'package:terrascale/terrascale.dart';

        Future<void> listedTotals(String apiKey) async {
          final client = TerraScaleClient(url: 'https://terrascale.tech', token: apiKey);
          try {
            final answer = await client.db('main').collection('movements').aggregate(
              options: AggregateOptions(
                where: Filter.inGroups(['location', 'variant'], [['north', 'red'], ['south', 'blue']]),
                groupBy: ['location', 'variant'],
                metrics: [AggregateMetric('quantity', AggregateFunction.sum, field: 'quantity')],
                explain: true,
                numbers: AggregateNumbers.text,
              ),
            );
            for (final row in answer.rows) {
              print('${row['location']} ${row['variant']} ${row['quantity']}');
            }
            print(answer.plan?.summary);
          } finally {
            client.close();
          }
        }
        """;

    public static readonly DocsCodeTab[] Tabs =
    [
        new("Python", "Python", Python),
        new("Kotlin", "Kotlin", Kotlin),
        new("Swift", "Swift", Swift),
        new("Dart", "Dart", Dart),
    ];
}
