namespace TerraScale.Server.Features.Hosting.Background;

public sealed record BackgroundOptions
{
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan TakeoverSilence { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaxCronCatchUp { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan MaxTimerWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan QueueFallbackPollInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan JobFallbackPollInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan TickCleanupInterval { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan TickRetention { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan RegionCacheLifetime { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan AckPatience { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan AckRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public int MaxConcurrentPerServer { get; init; } = Math.Max(4, Environment.ProcessorCount * 2);
    public int MaxConcurrentPerApp { get; init; } = 4;
    public int WebPressureThreshold { get; init; } = 64;
    public int CronRecoveryBatch { get; init; } = 16;
    public int JobScanLimit { get; init; } = 64;
    public int MaxCronAttempts { get; init; } = 3;
    public TimeSpan DefaultInvocationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int AppScanPageSize { get; init; } = 256;
    public TimeSpan MissingExportPause { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan CronTenantSpreadWindow { get; init; } = TimeSpan.FromMinutes(10);
    public int MaxTenantCronBatch { get; init; } = 64;
}
