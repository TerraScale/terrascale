namespace TerraScale.Hosting;

public sealed record AppSpan(string Service, string Operation, long StartMicroseconds, long DurationMicroseconds, string Outcome);

public sealed class AppTrace(string traceId, int limit = 200)
{
    private readonly Lock gate = new();
    private readonly List<AppSpan> spans = [];
    private int dropped;

    public string TraceId { get; } = traceId;

    public void Add(AppSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        lock (gate)
        {
            if (spans.Count < limit)
            {
                spans.Add(span);
            }
            else
            {
                dropped++;
            }
        }
    }

    public (IReadOnlyList<AppSpan> Spans, int Dropped) Read()
    {
        lock (gate)
        {
            return (spans.ToArray(), dropped);
        }
    }
}
