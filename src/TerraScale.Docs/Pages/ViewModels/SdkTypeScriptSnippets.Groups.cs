namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string GroupAggregates = """
        const byGroup = unwrap(
          await movements.aggregate({
            where: (f) => f.inGroups(['location', 'variant'], [['north', 'red'], ['south', 'blue']]),
            groupBy: ['location', 'variant'],
            metrics: [{ as: 'quantity', function: 'sum', field: 'quantity' }],
            numbers: 'text',
            explain: true
          })
        )

        for (const row of byGroup.rows) {
          console.log(row.location, row.variant, BigInt(String(row.quantity)))
        }
        console.log(byGroup.plan?.covering, byGroup.plan?.summary)
        """;
}
