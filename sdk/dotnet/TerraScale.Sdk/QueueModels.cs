using System.Text;
using System.Text.Json;

namespace TerraScale.Sdk;

public static class QueueJobStatuses
{
    public const string Pending = "pending";

    public const string Leased = "leased";

    public const string Completed = "completed";

    public const string Cancelled = "cancelled";

    public const string Failed = "failed";

    public const string Unconfirmed = "unconfirmed";
}

public sealed record QueueJob(
    string Id,
    string Queue,
    string Status,
    DateTimeOffset AvailableAt,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record JobLease<T>(QueueJob Job, string Receipt, T Payload, DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(builder,
        (nameof(Job), Job), (nameof(Receipt), SdkRedaction.Redacted), (nameof(Payload), SdkRedaction.Redacted),
        (nameof(ExpiresAt), ExpiresAt));
}

public readonly record struct NoJobAvailable;

public sealed record ProjectEmailRequest(string Key, string To, string Subject, string Text, int DelaySeconds = 0)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(builder,
        (nameof(Key), SdkRedaction.Redacted), (nameof(To), SdkRedaction.Redacted), (nameof(Subject), SdkRedaction.Redacted),
        (nameof(Text), SdkRedaction.Redacted), (nameof(DelaySeconds), DelaySeconds));
}

internal sealed record LeaseJobRequest(int Seconds);
internal sealed record LeaseJobResponse(QueueJob? Job, string? Receipt, JsonElement? Payload, DateTimeOffset? ExpiresAt);
internal sealed record CompleteJobRequest(string Receipt);
internal sealed record ReleaseJobRequest(string Receipt, int DelaySeconds);

public readonly union LeaseJobOutcome<T>(JobLease<T>, NoJobAvailable, ApiFailure) : ISdkOutcome<LeaseJobOutcome<T>>
{
    static LeaseJobOutcome<T> ISdkOutcome<LeaseJobOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EnqueueJobOutcome(QueueJob, ApiFailure) : ISdkOutcome<EnqueueJobOutcome>
{
    static EnqueueJobOutcome ISdkOutcome<EnqueueJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetJobOutcome(QueueJob, ApiFailure) : ISdkOutcome<GetJobOutcome>
{
    static GetJobOutcome ISdkOutcome<GetJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CompleteJobOutcome(QueueJob, ApiFailure) : ISdkOutcome<CompleteJobOutcome>
{
    static CompleteJobOutcome ISdkOutcome<CompleteJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ReleaseJobOutcome(QueueJob, ApiFailure) : ISdkOutcome<ReleaseJobOutcome>
{
    static ReleaseJobOutcome ISdkOutcome<ReleaseJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CancelJobOutcome(QueueJob, ApiFailure) : ISdkOutcome<CancelJobOutcome>
{
    static CancelJobOutcome ISdkOutcome<CancelJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SendEmailOutcome(QueueJob, ApiFailure) : ISdkOutcome<SendEmailOutcome>
{
    static SendEmailOutcome ISdkOutcome<SendEmailOutcome>.FromFailure(ApiFailure failure) => failure;
}
