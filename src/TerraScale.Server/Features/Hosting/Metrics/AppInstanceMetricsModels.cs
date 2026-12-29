namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed record AppInstanceNodeMetrics(
    string Node,
    int InstancesNow,
    long Calls,
    long Starts,
    long Hits,
    long StartFailures,
    long? StartP50Micros,
    long? StartP95Micros,
    long MemoryBytes,
    long EvictionsIdle,
    long EvictionsAge,
    long EvictionsMemory,
    long EvictionsDeploy,
    long EvictionsShutdown,
    long EvictionsEvicted,
    long EvictionsFault,
    long EvictionsMemoryLimit);
