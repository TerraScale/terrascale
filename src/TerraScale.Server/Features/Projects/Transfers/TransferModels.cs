using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public static class TransferStates
{
    public const string Pending = "pending";
    public const string Accepting = "accepting";
    public const string Scheduled = "scheduled";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Declined = "declined";
    public const string Expired = "expired";

    public static bool IsOpen(string state) => state is Pending or Accepting or Scheduled;

    public static bool IsFencing(string state) => state is Accepting or Scheduled;
}

public static class TransferKinds
{
    public const string User = "user";
    public const string Admin = "admin";
}

public static class PreviousOwnerRoles
{
    public const string Leave = "leave";
    public const string Admin = "admin";
    public const string Member = "member";
    public const string Viewer = "viewer";

    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => Leave,
        Leave or "none" => Leave,
        Admin => Admin,
        Member => Member,
        Viewer => Viewer,
        { } => null,
    };
}

public sealed record ProjectTransfer(
    string Id,
    string ProjectId,
    string ProjectName,
    string Kind,
    string State,
    string FromUserId,
    string FromName,
    string ToEmail,
    string? ToUserId,
    string PreviousOwnerRole,
    string? Note,
    bool Personal,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt,
    DateTimeOffset? SwitchAt,
    DateTimeOffset? FenceStart,
    DateTimeOffset? SwitchedAt,
    DateTimeOffset? EndedAt,
    int HoldHours,
    int Reschedules,
    string? RescheduleReason,
    string? NewName,
    long Version,
    string? AdminActor,
    string? AdminReason,
    string? AdminProof,
    bool KeepPlanOverride,
    string? Followups)
{
    public string? Reminded { get; init; }

    public string? LaggingNodes { get; init; }

    public string? AcceptedCosts { get; init; }

    public DateTimeOffset? CaughtUpAt { get; init; }

    public IReadOnlyList<string> LaggingRegions => CaughtUpAt is null ? TransferLag.Regions(LaggingNodes) : [];

    public bool IsOpen => TransferStates.IsOpen(State);

    public bool IsFencing => TransferStates.IsFencing(State);
}

public sealed record TransferBlocker(string Code, string Message, string? Resource = null, long? Limit = null, long? Used = null, long? After = null);

public sealed record TransferWarning(string Code, string Message);

public sealed record TransferLimitRow(string Resource, string Label, long Now, long After, long? Limit);

public sealed record TransferFitReport(
    bool Fits,
    string PlanSlug,
    string PlanName,
    long MonthlyPriceCents,
    string Currency,
    IReadOnlyList<TransferLimitRow> Limits,
    IReadOnlyList<TransferBlocker> Blockers,
    IReadOnlyList<TransferWarning> Warnings,
    long ProjectOperationsLast30Days,
    long ExpectedOperationsRestOfMonth,
    bool EndsPlanOverride,
    string? PlanOverrideSlug);

public sealed record TransferContents(
    int Databases,
    int Tenants,
    int Buckets,
    int Apps,
    int CustomDomains,
    int Members,
    int PendingInvites,
    int PendingInvitesFromSender,
    int ApiKeys,
    int ApiKeysFromSender,
    int Webhooks,
    int WebhookHosts,
    int OAuthClients,
    int SignInClients,
    long StorageBytes,
    bool UsesContainers,
    bool UsesRegistry);

public sealed record TransferView(
    string Id,
    string ProjectId,
    string ProjectName,
    string Kind,
    string State,
    string Direction,
    string FromName,
    string ToEmail,
    string PreviousOwnerRole,
    string? Note,
    bool Personal,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt,
    DateTimeOffset? SwitchAt,
    DateTimeOffset? SwitchedAt,
    DateTimeOffset? EndedAt,
    int HoldHours,
    int Reschedules,
    string? RescheduleReason,
    string? NewName,
    DateTimeOffset? FenceStart,
    IReadOnlyList<string> LaggingRegions,
    DateTimeOffset? CaughtUpAt);

public sealed record TransferReview(
    TransferView Transfer,
    TransferContents Contents,
    TransferFitReport Fit,
    bool NameTaken,
    string? SuggestedName,
    int HoldHours,
    TransferDetails? Details = null);

public sealed record TransferDetails(
    IReadOnlyList<TerraScale.Server.Features.Projects.Members.ProjectMemberInfo> Members,
    IReadOnlyList<TerraScale.Server.Features.Projects.Members.ProjectInviteInfo> Invites,
    IReadOnlyList<ApiKeyInfo> Keys);

public sealed record TransferListResponse(IReadOnlyList<TransferView> Incoming, IReadOnlyList<TransferView> Outgoing);

public sealed record CreateTransferRequest(
    string? ToEmail,
    string? ConfirmName,
    string? PreviousOwnerRole = null,
    string? Note = null,
    string? Password = null,
    string? Code = null);

public sealed record AcceptTransferRequest(
    string? ConfirmName,
    string? PreviousOwnerRole = null,
    string? NewName = null,
    string? Password = null,
    string? Code = null);

public sealed record CancelTransferByTokenRequest(string? Token);

public sealed record BlockTransfersRequest(string? Token);

public sealed record AdminTransferRequest(
    string? ProjectId,
    string? ToEmail,
    string? Reason,
    string? Proof,
    string? PreviousOwnerRole = null,
    bool KeepPlanOverride = false,
    string? Password = null,
    string? Code = null);

public sealed record TransferCancelled(bool Cancelled, string TransferId, string State);

public sealed record TransferBlockState(bool Blocked);

public readonly record struct TransferNotFound(string Message);

public readonly record struct TransferConflict(string Code, string Message);

public readonly record struct TransferRefused(int Status, string Code, string Message);

public readonly union TransferLookupOutcome(ProjectTransfer, TransferNotFound, SystemStorageError);

public readonly union TransferListOutcome(IReadOnlyList<ProjectTransfer>, SystemStorageError);

public readonly union TransferWriteOutcome(ProjectTransfer, TransferNotFound, TransferConflict, SystemStorageError);
