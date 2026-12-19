namespace TerraScale.Server;

public sealed record StripeConfig(string SecretKey, string WebhookSecret, string ProPriceId, string ScalePriceId)
{
    public const string PriceIdPrefix = "price_";

    public const string DefaultApiBase = "https://api.stripe.com";

    public string ApiBase { get; init; } = DefaultApiBase;

    public bool HasSecretKey => SecretKey.Length > 0;

    public bool HasWebhookSecret => WebhookSecret.Length > 0;

    public string? PortalConfigurationId { get; init; }

    public string HobbyPriceId { get; init; } = string.Empty;

    public string EnterprisePriceId { get; init; } = string.Empty;

    private string[] ConfiguredPrices => [.. new[] { ProPriceId, HobbyPriceId, EnterprisePriceId, ScalePriceId }.Where(static id => id.Length > 0)];

    public bool PriceIdsValid => IsValidPriceId(ProPriceId) && ConfiguredPrices.All(IsValidPriceId)
        && ConfiguredPrices.Distinct(StringComparer.Ordinal).Count() == ConfiguredPrices.Length;

    public bool IsConfigured => HasSecretKey && HasWebhookSecret && PriceIdsValid;

    public bool IsPartial =>
        !IsConfigured && (HasSecretKey || HasWebhookSecret || ConfiguredPrices.Length > 0);

    public IReadOnlyList<string> MissingPieces()
    {
        List<string> missing = [];
        if (!HasSecretKey)
        {
            missing.Add("TS_STRIPE_SECRET_KEY (or STRIPE_SECRET_KEY_FILE)");
        }

        if (!HasWebhookSecret)
        {
            missing.Add("TS_STRIPE_WEBHOOK_SECRET (or STRIPE_WEBHOOK_SECRET_FILE)");
        }

        if (!IsValidPriceId(ProPriceId))
        {
            missing.Add("TS_STRIPE_PRICE_PRO (a Stripe price_ id)");
        }

        if (!PriceIdsValid)
        {
            missing.Add("distinct valid Stripe price_ IDs for configured plans");
        }

        return missing;
    }

    public static bool IsValidPriceId(string priceId) =>
        priceId.Length is > 6 and <= 255
        && priceId.StartsWith(PriceIdPrefix, StringComparison.Ordinal)
        && priceId.AsSpan(PriceIdPrefix.Length).IndexOfAnyExcept(PriceIdCharacters) < 0;

    private static readonly System.Buffers.SearchValues<char> PriceIdCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");
}
