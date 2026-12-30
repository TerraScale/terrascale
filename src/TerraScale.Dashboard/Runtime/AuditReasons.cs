namespace TerraScale.Dashboard.Runtime;

public static class AuditReasons
{
    public const string Field = "reason";
    public const string EmailVerified = "email_unverified";

    public static bool Is(AuditLogEntry entry, string reason) => string.Equals(CodeOf(entry), reason, StringComparison.Ordinal);

    public static string? Describe(AuditLogEntry entry) => CodeOf(entry) switch
    {
        EmailVerified => "Made before the email address was verified",
        "member_removed" => "The member who made it was removed",
        "inherited_access_review" => "Revoked in the access review after the ownership transfer",
        "inherited_access_schedule" => "Reached the end date set after the ownership transfer",
        _ => null,
    };

    private static string? CodeOf(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata is { } details && details.TryGetValue(Field, out var reason) ? reason : null;
    }
}
