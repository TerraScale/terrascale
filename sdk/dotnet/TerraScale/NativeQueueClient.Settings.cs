namespace TerraScale;

public sealed partial class NativeQueueClient
{
    public Task<ConfigureQueueOutcome> ConfigureAsync(QueueConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<ConfigureQueueOutcome>(invalidName);
        }
        if (configuration.MaxAttempts is < 1 or > 100)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Max attempts must be from 1 to 100."));
        }
        if (configuration.VisibilitySeconds is < 1 or > 3600)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Visibility seconds must be from 1 to 3600."));
        }
        if (configuration.DeduplicationSeconds is < 1 or > 604_800)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Deduplication seconds must be from 1 to 604800."));
        }
        if (configuration.MaxInFlight is < 0 or > 100_000)
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("Max in flight must be from 0 to 100000; 0 removes the limit."));
        }
        if (configuration.RateLimit is { Messages: < 0 or > 1_000_000 } or { Seconds: < 1 or > 3600 })
        {
            return Task.FromResult<ConfigureQueueOutcome>(MessagingNames.Invalid("A rate limit has 0 to 1000000 messages in 1 to 3600 seconds; 0 messages removes the limit."));
        }
        return Transport.SendBodyAsync<QueueConfiguration, QueueStats, ConfigureQueueOutcome>(
            HttpMethod.Patch,
            _path,
            configuration,
            SdkWireJsonContext.Default.QueueConfiguration,
            SdkWireJsonContext.Default.QueueStats,
            static stats => stats,
            cancellationToken);
    }

    public Task<ConfigureQueueOutcome> PauseAsync(CancellationToken cancellationToken = default) =>
        ConfigureAsync(new QueueConfiguration { Paused = true }, cancellationToken);

    public Task<ConfigureQueueOutcome> ResumeAsync(CancellationToken cancellationToken = default) =>
        ConfigureAsync(new QueueConfiguration { Paused = false }, cancellationToken);

    public Task<QueueMutationOutcome> CancelAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueMutationOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(id))
        {
            return Task.FromResult<QueueMutationOutcome>(MessagingNames.Invalid("Message id must not be empty."));
        }
        return Transport.DeleteAsync<QueueMutation, QueueMutationOutcome>(
            $"{_path}/messages/{SdkPath.Segment(id)}",
            SdkWireJsonContext.Default.QueueMutation,
            static cancelled => cancelled,
            cancellationToken);
    }

    private static ApiFailure? LeaseError(IReadOnlyList<QueueLeaseRef>? messages)
    {
        if (messages is null)
        {
            return null;
        }
        if (messages.Count > MaxBatchMessages)
        {
            return MessagingNames.Invalid($"A queue ack batch holds at most {MaxBatchMessages} messages.");
        }
        for (var i = 0; i < messages.Count; i++)
        {
            if (string.IsNullOrEmpty(messages[i].Id) || string.IsNullOrEmpty(messages[i].Lease))
            {
                return MessagingNames.Invalid("A queue message id and lease are required.");
            }
        }
        return null;
    }

    public Task<QueueReleaseOutcome> ReleaseAsync(IReadOnlyList<QueueLeaseRef> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<QueueReleaseOutcome>(invalidName);
        }
        if (messages.Count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<QueueReleaseOutcome>(MessagingNames.Invalid($"One release holds 1 to {MaxBatchMessages} messages."));
        }
        if (LeaseError(messages) is { } leaseError)
        {
            return Task.FromResult<QueueReleaseOutcome>(leaseError);
        }
        return Transport.SendBodyAsync<QueueReleaseRequest, QueueReleaseResponse, QueueReleaseOutcome>(
            HttpMethod.Post,
            $"{_path}/release",
            new QueueReleaseRequest(messages),
            SdkWireJsonContext.Default.QueueReleaseRequest,
            SdkWireJsonContext.Default.QueueReleaseResponse,
            static value => value,
            cancellationToken);
    }

    private async Task HandBackAsync(List<QueueLeaseRef> messages)
    {
        for (var from = 0; from < messages.Count; from += MaxBatchMessages)
        {
            var part = messages.GetRange(from, Math.Min(MaxBatchMessages, messages.Count - from));
            if (await ReleaseAsync(part, CancellationToken.None).ConfigureAwait(false) is ApiFailure { StatusCode: 404 or 405 })
            {
                await Parallel.ForEachAsync(part, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (message, _) =>
                    await RetryAsync(message.Id, message.Lease, TimeSpan.Zero, null, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            }
        }
    }
}

internal sealed record QueueReleaseRequest(IReadOnlyList<QueueLeaseRef> Messages);
