using System.Globalization;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record TransferTiming(TimeSpan? TestHold, TimeSpan MinimumDelay, TimeSpan Lead, TimeSpan RetryDelay, TimeSpan StuckRetryDelay)
{
    public const string TestHoldVariable = "TS_TRANSFER_TEST_HOLD_SECONDS";
    public const string TestRetryVariable = "TS_TRANSFER_TEST_RETRY_SECONDS";
    public const string TestStorageVariable = "TS_TRANSFER_TEST_STORAGE_LIMIT_BYTES";

    public long? TestStorageLimit { get; init; }

    public static TransferTiming Production { get; } = new(null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));

    public TimeSpan Delay(int holdHours)
    {
        var hold = TestHold ?? TimeSpan.FromHours(holdHours);
        return hold > MinimumDelay ? hold : MinimumDelay;
    }

    public static TransferTiming From(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsLocalDev || Seconds(TestHoldVariable) is not { } hold)
        {
            return Production;
        }

        var retry = Seconds(TestRetryVariable) ?? TimeSpan.FromSeconds(5);
        var storage = long.TryParse(Environment.GetEnvironmentVariable(TestStorageVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes > 0 ? bytes : (long?)null;
        return new TransferTiming(hold, TimeSpan.FromSeconds(4), hold / 2, retry, retry) { TestStorageLimit = storage };
    }

    private static TimeSpan? Seconds(string variable) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 3600
            ? TimeSpan.FromSeconds(seconds)
            : null;
}
