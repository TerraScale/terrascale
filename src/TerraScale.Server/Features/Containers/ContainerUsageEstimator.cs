using System.Globalization;

namespace TerraScale.Server.Features.Containers;

public static class ContainerUsageEstimator
{
    public const int Decimals = 6;

    private const decimal CpuNanosPerCoreHour = 3_600_000_000_000m;
    private const decimal BytesPerGib = 1_073_741_824m;
    private const decimal ByteSecondsPerGibHour = BytesPerGib * 3_600m;

    public static ContainerUsageEstimate Estimate(
        ContainerUsageRates rates,
        ContainerUsageAmounts totals,
        ContainerUsageAmounts finalTotals,
        bool complete)
    {
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(finalTotals);
        var total = Amount(rates, totals);
        var final = Amount(rates, finalTotals);
        return new ContainerUsageEstimate(
            rates.Currency,
            new ContainerUsageRateCard(
                Format(rates.CpuCoreHour),
                Format(rates.MemoryGibHour),
                Format(rates.NetworkEgressGib),
                Format(rates.NetworkIngressGib)),
            Format(final),
            Format(total - final),
            Format(total),
            complete,
            Charged: false);
    }

    public static decimal Amount(ContainerUsageRates rates, ContainerUsageAmounts amounts)
    {
        ArgumentNullException.ThrowIfNull(rates);
        ArgumentNullException.ThrowIfNull(amounts);
        var exact =
            (amounts.CpuNanos * rates.CpuCoreHour / CpuNanosPerCoreHour)
            + (amounts.MemoryByteSeconds * rates.MemoryGibHour / ByteSecondsPerGibHour)
            + (amounts.NetTxBytes * rates.NetworkEgressGib / BytesPerGib)
            + (amounts.NetRxBytes * rates.NetworkIngressGib / BytesPerGib);
        return decimal.Round(exact, Decimals, MidpointRounding.ToEven);
    }

    private static string Format(decimal value) =>
        value.ToString(value.Scale > Decimals ? "0.############################" : "F" + Decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
