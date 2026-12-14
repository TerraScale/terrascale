using System.Globalization;

namespace TerraScale.Ui.Runtime;

public static class DashboardFormat
{
    private const double Kilobyte = 1024d;

    public static string Bytes(long bytes)
    {
        if (bytes < 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        var value = bytes / Kilobyte;
        var unit = 0;
        while (value >= Kilobyte && unit < units.Length - 1)
        {
            value /= Kilobyte;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Compact(long value) => value switch
    {
        >= 1_000_000_000L => string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000_000d:0.#}B"),
        >= 1_000_000L => string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000d:0.#}M"),
        >= 1_000L => string.Create(CultureInfo.InvariantCulture, $"{value / 1_000d:0.#}K"),
        < 1_000L => value.ToString(CultureInfo.InvariantCulture),
    };

    public static string Date(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    public static string Time(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public static string Percent(double ratio) => ratio.ToString("0.#%", CultureInfo.InvariantCulture);

    public static string UsageRates(TerraScale.Sdk.BillingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan switch
        {
            { Slug: "hobby" } => "Fixed database operation limit · upgrade to Pro for more",
            { Slug: "pro", PerMillionRequestsCents: { } rate } =>
                string.Create(CultureInfo.InvariantCulture, $"${rate / 100m:0.00} per million extra database operations · opt in with a cap"),
            { Slug: "enterprise", PerMillionRequestsCents: { } requests, PerGiBMonthCents: { } storage } =>
                string.Create(CultureInfo.InvariantCulture, $"${requests / 100m:0.00} per million database operations from the first operation and ${storage / 100m:0.00} per GiB-month"),
            { Slug: "enterprise" } => "metered usage from the first database operation",
            _ => "Fixed database operation limit",
        };
    }

    public static string MonthlyPrice(long cents, string currency)
    {
        var symbol = string.Equals(currency, "usd", StringComparison.OrdinalIgnoreCase) ? "$" : $"{currency.ToUpperInvariant()} ";
        var amount = (cents / 100m).ToString(cents % 100 == 0 ? "0" : "0.00", CultureInfo.InvariantCulture);
        return cents == 0 ? $"{symbol}0" : $"{symbol}{amount}/mo";
    }
}
