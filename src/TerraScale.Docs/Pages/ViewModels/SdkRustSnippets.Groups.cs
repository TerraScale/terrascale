namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string GroupAggregates = """
        let by_group = movements
            .aggregate_with(
                &AggregateRequest {
                    filter: Some(Filter::in_groups(["location", "variant"], [vec!["north", "red"], vec!["south", "blue"]])),
                    group_by: Some(vec!["location".into(), "variant".into()]),
                    metrics: Some(vec![AggregateMetric::new("quantity", AggregateFunction::Sum, Some("quantity"))]),
                },
                &AggregateOptions::new().numbers(AggregateNumbers::Text).explain(),
                None,
            )
            .await?;
        for row in &by_group.rows {
            println!("{:?} {:?} {:?}", row.get("location"), row.get("variant"), row.get("quantity"));
        }
        if let Some(plan) = &by_group.plan {
            println!("{}", plan.summary);
        }
        """;
}
