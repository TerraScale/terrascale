using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Tenancy;

internal static class PersonalIssueReasons
{
    internal const string QuotaCode = "quota";
    internal const string OwnerDisabledCode = "owner_disabled";
    internal const string SettingsCode = "settings";
    internal const string ConflictCode = "conflict";
    internal const string UnavailableCode = "unavailable";
    internal const string PlatformCode = "platform";
    internal const string UnexpectedCode = "unexpected";

    private const char Separator = '|';
    private const int MaxMessageLength = 400;

    internal static readonly PersonalIssueReason OwnerDisabled =
        new(OwnerDisabledCode, "Databases are disabled for this project's owner.");

    internal static readonly PersonalIssueReason Settings =
        new(SettingsCode, "The person tenant type's databases could not be reserved. Check the project's tenancy settings.");

    internal static readonly PersonalIssueReason Conflict =
        new(ConflictCode, "Another change to this tenant was in progress. It will be retried.");

    internal static readonly PersonalIssueReason Unavailable =
        new(UnavailableCode, "Provisioning was briefly unavailable. It will be retried.");

    internal static readonly PersonalIssueReason Platform =
        new(PlatformCode, "The internal TerraScale project is not provisioned yet.");

    internal static readonly PersonalIssueReason Unexpected =
        new(UnexpectedCode, "Provisioning failed unexpectedly. It will be retried.");

    private const string BlockedFallback = "Provisioning is blocked until the project or plan changes.";
    private const string PendingFallback = "Provisioning has not finished yet.";

    internal static PersonalIssueReason Quota(PlanLimitExceeded exceeded) =>
        new(QuotaCode, Clip($"The {exceeded.PlanSlug} plan allows {exceeded.Limit} for {exceeded.Resource}."));

    internal static string Encode(PersonalIssueReason reason) => reason.Code + Separator + Clip(reason.Message);

    internal static string Describe(string? stored, bool blocked)
    {
        if (stored is { Length: > 0 } text
            && text.IndexOf(Separator, StringComparison.Ordinal) is var split and > 0
            && IsKnown(text[..split])
            && text[(split + 1)..] is { Length: > 0 } message)
        {
            return message;
        }

        return blocked ? BlockedFallback : PendingFallback;
    }

    private static bool IsKnown(string code) =>
        code is QuotaCode or OwnerDisabledCode or SettingsCode or ConflictCode or UnavailableCode or PlatformCode or UnexpectedCode;

    private static string Clip(string value) => value.Length <= MaxMessageLength ? value : value[..MaxMessageLength];
}
