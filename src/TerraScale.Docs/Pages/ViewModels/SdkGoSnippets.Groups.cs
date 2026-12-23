namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string GroupAggregates = """
        byGroup, err := movements.Aggregate(ctx, terrascale.AggregateRequest{
            Where:   terrascale.Ptr(terrascale.InGroups([]string{"location", "variant"}, [][]any{{"north", "red"}, {"south", "blue"}})),
            GroupBy: []string{"location", "variant"},
            Metrics: []terrascale.AggregateMetric{terrascale.Metric("quantity", terrascale.AggSum, "quantity")},
            Numbers: terrascale.AggregateNumbersText,
            Explain: true,
        })
        if err != nil {
            return err
        }
        for _, row := range byGroup.Rows {
            fmt.Println(row["location"], row["variant"], row["quantity"])
        }
        fmt.Println(byGroup.Plan.Covering, byGroup.Plan.Summary)
        """;
}
