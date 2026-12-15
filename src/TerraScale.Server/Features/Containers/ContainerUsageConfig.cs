using System.Globalization;

namespace TerraScale.Server.Features.Containers;

public sealed record ContainerUsageRates(
    string Currency,
    decimal CpuCoreHour,
    decimal MemoryGibHour,
    decimal NetworkEgressGib,
    decimal NetworkIngressGib);

public sealed record ContainerUsageConfig(string Directory, ContainerUsageRates? Rates)
{
    public const string DirectoryVariable = "TS_CONTAINER_USAGE_DIR";
    public const string CurrencyVariable = "TS_CONTAINER_RATE_CURRENCY";
    public const string CpuCoreHourVariable = "TS_CONTAINER_RATE_CPU_CORE_HOUR";
    public const string MemoryGibHourVariable = "TS_CONTAINER_RATE_MEMORY_GIB_HOUR";
    public const string NetworkEgressGibVariable = "TS_CONTAINER_RATE_NET_EGRESS_GIB";
    public const string NetworkIngressGibVariable = "TS_CONTAINER_RATE_NET_INGRESS_GIB";

    private static readonly string[] RateVariables =
        [CurrencyVariable, CpuCoreHourVariable, MemoryGibHourVariable, NetworkEgressGibVariable, NetworkIngressGibVariable];

    public static ContainerUsageConfig? FromEnvironment() =>
        Parse(static name => Environment.GetEnvironmentVariable(name));

    public static ContainerUsageConfig? Parse(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var directory = Read(read, DirectoryVariable);
        var rateCount = RateVariables.Count(name => Read(read, name) is not null);
        if (directory is null)
        {
            return rateCount == 0
                ? null
                : throw new InvalidOperationException($"Set {DirectoryVariable} before configuring container usage rates.");
        }

        if (!Path.IsPathFullyQualified(directory))
        {
            throw new InvalidOperationException($"{DirectoryVariable} must be an absolute path.");
        }

        if (rateCount != 0 && rateCount != RateVariables.Length)
        {
            throw new InvalidOperationException($"Set all of {string.Join(", ", RateVariables)} or none of them.");
        }

        var rates = rateCount == 0
            ? null
            : new ContainerUsageRates(
                Currency(Read(read, CurrencyVariable)!),
                Rate(read, CpuCoreHourVariable),
                Rate(read, MemoryGibHourVariable),
                Rate(read, NetworkEgressGibVariable),
                Rate(read, NetworkIngressGibVariable));
        return new ContainerUsageConfig(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), rates);
    }

    private static string? Read(Func<string, string?> read, string name) =>
        read(name)?.Trim() is { Length: > 0 } value ? value : null;

    private static string Currency(string value) =>
        value is { Length: 3 } && value.All(char.IsAsciiLetterUpper)
            ? value
            : throw new InvalidOperationException($"{CurrencyVariable} must be a three-letter upper-case currency code.");

    private static decimal Rate(Func<string, string?> read, string name) =>
        decimal.TryParse(Read(read, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) && rate >= 0
            ? rate
            : throw new InvalidOperationException($"{name} must be a non-negative decimal number such as 0.0125.");
}
