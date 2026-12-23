using System.Globalization;

namespace TerraScale.Dashboard.Pages.Transfers.Models;

public sealed record TransferPageModel(
    DashboardUser User,
    string TransferId,
    ProjectTransferInfo? Transfer,
    ProjectTransferReview? Review,
    bool MfaEnabled,
    DashboardError? Error,
    string? Notice = null);

public sealed record TransferLinkModel(string Kind, string Token, bool Done, string? Message, DashboardError? Error);

public sealed record TransferAccessModel(DashboardUser User, string TransferId, InheritedAccessInfo? Access, DashboardError? Error, string? Notice = null);

public static class TransferRoutes
{
    public const string Root = "/transfers";
    public const string Review = Root + "/{transferId}";
    public const string Access = Root + "/{transferId}/access";
    public const string CancelLink = Root + "/cancel";
    public const string BlockLink = Root + "/block";
    public const string TokenField = "token";
    public const string IntentField = "intent";
    public const int MaxTokenLength = 128;
    public const int MaxIdLength = 64;

    public static string ReviewUrl(string transferId) => $"{Root}/{Uri.EscapeDataString(transferId)}";

    public static string AccessUrl(string transferId) => $"{ReviewUrl(transferId)}/access";

    public static string LinkUrl(string kind, string token) =>
        DashboardUrls.Append(kind == "block" ? BlockLink : CancelLink, TokenField, token);

    public static string IdOf(string? raw) =>
        raw is { Length: > 0 and <= MaxIdLength } id && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? id : string.Empty;

    public static string TokenOf(string? raw) =>
        raw is { Length: > 0 and <= MaxTokenLength } token && token.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? token : string.Empty;

    public static string When(DateTimeOffset? at) =>
        at is { } value ? value.UtcDateTime.ToString("MMM d, yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture) : "—";

    public static string RoleLabel(string role) => role switch
    {
        PreviousOwnerRoles.Admin => "Stays as admin",
        PreviousOwnerRoles.Member => "Stays as member",
        PreviousOwnerRoles.Viewer => "Stays as viewer",
        string => "Leaves the project",
    };

    public static string StateLabel(ProjectTransferInfo transfer) => transfer.State switch
    {
        "pending" => "Waiting for an answer",
        "accepting" => "Being accepted",
        "scheduled" => "Accepted, moving soon",
        "completed" => "Moved",
        "cancelled" => "Cancelled",
        "declined" => "Declined",
        "expired" => "Expired",
        string => transfer.State,
    };

    public static string StateTone(ProjectTransferInfo transfer) => transfer.State switch
    {
        "pending" or "accepting" or "scheduled" => DashboardTones.Info,
        "completed" => DashboardTones.Ok,
        string => DashboardTones.Muted,
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        < 1L << 10 => $"{bytes} B",
    };

    public static string Limit(long? limit) => limit is { } value ? value.ToString("N0", CultureInfo.InvariantCulture) : "No limit";
}
