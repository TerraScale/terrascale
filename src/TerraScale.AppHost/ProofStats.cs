namespace TerraScale.AppHost;

internal sealed record LatencySummary(int Samples, double MinMs, double P50Ms, double P95Ms, double P99Ms, double MaxMs, double MeanMs)
{
    public static LatencySummary From(IReadOnlyCollection<double> samples)
    {
        if (samples.Count == 0)
        {
            return new LatencySummary(0, 0, 0, 0, 0, 0, 0);
        }

        var sorted = samples.Order().ToArray();
        return new LatencySummary(
            sorted.Length,
            Round(sorted[0]),
            Round(Percentile(sorted, 0.50)),
            Round(Percentile(sorted, 0.95)),
            Round(Percentile(sorted, 0.99)),
            Round(sorted[^1]),
            Round(sorted.Average()));
    }

    private static double Percentile(double[] sorted, double quantile)
    {
        var rank = quantile * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * (rank - lower));
    }

    private static double Round(double value) => Math.Round(value, 2);
}

internal sealed class ProofChecks
{
    private readonly Lock _gate = new();
    private readonly List<CheckResult> _results = [];

    public IReadOnlyList<CheckResult> Results
    {
        get
        {
            lock (_gate)
            {
                return [.. _results];
            }
        }
    }

    public bool Passed => Results.All(static r => r.Passed);

    public bool Check(string scenario, bool condition, string name, string detail = "")
    {
        lock (_gate)
        {
            _results.Add(new CheckResult(scenario, name, condition, detail));
        }

        Console.WriteLine($"  {(condition ? "PASS" : "FAIL")}  [{scenario}] {name}{(detail.Length > 0 ? $" — {detail}" : string.Empty)}");
        return condition;
    }
}

internal sealed record CheckResult(string Scenario, string Name, bool Passed, string Detail);
