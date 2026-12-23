namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string GroupAggregates = """
        var byGroup = await movements.Aggregate()
            .Where(Filter.InGroups(["location", "variant"], ["north", "red"], ["south", "blue"]))
            .GroupBy("location", "variant")
            .Sum("quantity", "quantity")
            .WholeNumbersAsText()
            .Explain()
            .RunAsync();

        if (byGroup is AggregateResponse answer)
        {
            foreach (var row in answer.Rows)
            {
                Console.WriteLine($"{row["location"]} {row["variant"]}: {decimal.Parse(row["quantity"].GetString()!)}");
            }
            Console.WriteLine(answer.Plan?.Summary);
        }
        """;
}
