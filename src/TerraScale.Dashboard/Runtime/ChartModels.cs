namespace TerraScale.Dashboard.Runtime;

public readonly record struct BarChart;

public readonly record struct LineChart;

public readonly record struct StackedBarChart;

public readonly union ChartKind(BarChart, LineChart, StackedBarChart);

public sealed record ChartSeries(string Name, IReadOnlyList<double> Values, string Tone = DashboardTones.Accent);
