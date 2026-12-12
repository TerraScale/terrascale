using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Queues;

public sealed record ProjectEmailRequest(string Key, string To, string Subject, string Text, int DelaySeconds = 0);

public sealed partial class ProjectMail : BackgroundService
{
    public const string Queue = "ts-email";
    private const int MaxAttempts = 8;
    private const int LeaseSeconds = 90;
    private const int MaxPerProjectConcurrency = 4;
    private const int MaxGlobalConcurrency = 16;
    private const int CircuitBreakerThreshold = 3;
    private const int MaxEmailsPerProjectPerMinute = 120;
    private const int MaxEmailsPerRecipientPerMinute = 10;
    private const int MaxRateBuckets = 4096;
    private const int MaxPruneBatchesPerPass = 16;
    private const string SealExtractSalt = "terrascale:project-mail-seal:hkdf-extract-salt:v2";
    private const string SealKeyContext = "terrascale:project-mail-seal:v2";
    private const string SealKeyIdContext = "terrascale:project-mail-seal-id:v2";
    private const int SealKeySize = 32;
    private const int SealNonceSize = 12;
    private const int SealTagSize = 16;
    private const int SealKeyIdBytes = 8;

    private static readonly int[] RetryScheduleSeconds = [15, 30, 120, 600, 1800, 7200, 21600];
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan IdlePruneInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CancelCleanupBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    private readonly QueueStore _jobs;
    private readonly TimeProvider _clock;
    private readonly MailSeal _legacySeal;
    private readonly byte[] _sealKey;
    private readonly string _sealKeyId;
    private readonly ILogger<ProjectMail> _log;
    private readonly Dictionary<string, ProjectRunner> _runnersByProject;
    private readonly ProjectRunner[] _runners;
    private readonly QueueAuthority _authority;
    private readonly SemaphoreSlim _globalConcurrency = new(MaxGlobalConcurrency, MaxGlobalConcurrency);
    private readonly CancellationTokenSource _deliveryCancellation = new();
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly Lock _inFlightGate = new();
    private readonly HashSet<Task> _dispatches = [];
    private readonly Lock _rateGate = new();
    private readonly Dictionary<string, RateBucket> _projectRates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RateBucket> _recipientRates = new(StringComparer.Ordinal);
    private DateTimeOffset _nextRateSweepAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;
    private int _cursor;
    private int _closed;

    public ProjectMail(
        QueueStore jobs,
        ServerConfig server,
        MailConfig platformMail,
        QueueAuthority authority,
        TimeProvider clock,
        ILoggerFactory logs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(platformMail);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logs);
        _jobs = jobs;
        _clock = clock;
        _legacySeal = new MailSeal(server.MasterKey);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, server.MasterKey, Encoding.UTF8.GetBytes(SealExtractSalt));
        _sealKey = HKDF.Expand(HashAlgorithmName.SHA256, prk, SealKeySize, Encoding.UTF8.GetBytes(SealKeyContext));
        _sealKeyId = Convert.ToHexStringLower(HKDF.Expand(HashAlgorithmName.SHA256, prk, SealKeyIdBytes, Encoding.UTF8.GetBytes(SealKeyIdContext)));
        CryptographicOperations.ZeroMemory(prk);
        _log = logs.CreateLogger<ProjectMail>();
        _authority = authority;
        var loaded = LoadSenders(server.IsLocalDev, platformMail, clock, logs);
        _runnersByProject = new Dictionary<string, ProjectRunner>(loaded.Count, StringComparer.Ordinal);
        _runners = new ProjectRunner[loaded.Count];
        var index = 0;
        foreach (var pair in loaded)
        {
            var runner = new ProjectRunner(pair.Key, pair.Value);
            _runnersByProject.Add(pair.Key, runner);
            _runners[index++] = runner;
        }
    }

    internal static QueueFailure? ValidateRequest(ProjectEmailRequest request)
    {
        if (request is null
            || !QueueStore.ValidKey(request.Key)
            || MailHeaders.ValidateAddress(request.To) is not null
            || !HasValidDomainLabels(request.To)
            || string.IsNullOrWhiteSpace(request.Subject)
            || MailHeaders.ValidateText(request.Subject) is not null
            || string.IsNullOrWhiteSpace(request.Text)
            || request.Text.Contains('\0')
            || Encoding.UTF8.GetByteCount(request.Text) > 8192)
        {
            return new QueueFailure(400, "invalid_email",
                "Supply an idempotency key, one recipient, a subject and up to 8192 bytes of plain text.");
        }

        if (request.DelaySeconds is < 0 or > QueueStore.MaxDelaySeconds)
        {
            return new QueueFailure(400, "invalid_job",
                "Choose a queue, an idempotency key of 1–128 characters and a delay of 0–2592000 seconds.");
        }

        return null;
    }

    internal async ValueTask<QueueOutcome> EnqueueAsync(string projectId, string ownerId, ProjectEmailRequest request, CancellationToken ct)
    {
        if (!_runnersByProject.ContainsKey(projectId))
        {
            return new QueueFailure(503, "project_email_unavailable",
                "An operator must configure a separate mail sender for this project.");
        }

        if (ValidateRequest(request) is { } validationError)
        {
            return validationError;
        }

        if (!TryConsumeRate(projectId, request.To))
        {
            return new QueueFailure(429, "email_rate_limited",
                "Too many emails queued for this project or recipient. Retry shortly.");
        }

        var id = QueueStore.IdFor(projectId, Queue, request.Key);
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, ServerJson.Options)));
        var envelope = SealCompact(id, request);
        var outcome = await _jobs.EnqueueAsync(projectId, ownerId, Queue,
            new EnqueueJobRequest(request.Key, envelope, request.DelaySeconds), digest, ct);
        if (outcome is QueueJob)
        {
            Nudge();
        }
        return outcome;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _closed, 1);
        await base.StopAsync(cancellationToken);
        Task[] pending;
        lock (_inFlightGate)
        {
            pending = [.. _dispatches];
        }

        if (pending.Length == 0)
        {
            return;
        }

        LogDraining(_log, pending.Length);
        using var budget = new CancellationTokenSource(DrainBudget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            await Task.WhenAll(pending).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogDrainIncomplete(_log, PendingDispatchCount());
            await _deliveryCancellation.CancelAsync();
            using var cleanup = new CancellationTokenSource(CancelCleanupBudget, _clock);
            using var cleanupLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cleanup.Token);
            try
            {
                await Task.WhenAll(pending).WaitAsync(cleanupLinked.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public override void Dispose()
    {
        bool idle;
        lock (_inFlightGate)
        {
            idle = _dispatches.Count == 0;
        }

        _deliveryCancellation.Cancel();
        if (idle)
        {
            _globalConcurrency.Dispose();
            _deliveryCancellation.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _runners.Length > 0 ? PollInterval : IdlePruneInterval;
        Task<bool>? wake = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_authority.IsReady && Volatile.Read(ref _closed) == 0)
                {
                    if (_runners.Length > 0)
                    {
                        await PumpAsync(stoppingToken);
                    }
                    await PruneIfDueAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogLoopException(_log, ex);
            }

            try
            {
                wake ??= _wakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
                using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var delay = Task.Delay(interval, _clock, delayCancellation.Token);
                var completed = await Task.WhenAny(wake, delay);
                if (ReferenceEquals(completed, wake))
                {
                    wake = null;
                    while (_wakeup.Reader.TryRead(out _))
                    {
                    }
                }

                await delayCancellation.CancelAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        var now = _clock.GetUtcNow();
        var count = _runners.Length;
        var empty = new bool[count];
        var emptyCount = 0;
        var start = _cursor;
        _cursor = (start + 1) % count;

        for (var round = 0; round < MaxPerProjectConcurrency && emptyCount < count; round++)
        {
            var progressed = false;
            for (var offset = 0; offset < count; offset++)
            {
                if (stoppingToken.IsCancellationRequested || Volatile.Read(ref _closed) != 0)
                {
                    return;
                }

                var index = (start + offset) % count;
                if (empty[index])
                {
                    continue;
                }

                var runner = _runners[index];
                if (!runner.TryAcquireSlot(now))
                {
                    continue;
                }

                if (!_globalConcurrency.Wait(0, stoppingToken))
                {
                    runner.ReleaseSlot();
                    return;
                }

                QueueOutcome leased;
                try
                {
                    leased = await _jobs.LeaseAsync(runner.ProjectId, Queue, new LeaseJobRequest(LeaseSeconds), stoppingToken);
                }
                catch
                {
                    runner.ReleaseSlot();
                    _globalConcurrency.Release();
                    throw;
                }

                if (leased is JobLease { Job: { } job, Receipt: { } receipt, Payload: { } data })
                {
                    progressed = true;
                    var deliveryToken = _deliveryCancellation.Token;
                    Track(Task.Run(() => RunDispatchAsync(runner, job, receipt, data, deliveryToken), CancellationToken.None));
                    continue;
                }

                runner.ReleaseSlot();
                _globalConcurrency.Release();
                empty[index] = true;
                emptyCount++;
                if (leased is QueueFailure failure)
                {
                    LogLeaseFailure(_log, runner.ProjectId, failure.Status, failure.Code);
                }
            }

            if (!progressed)
            {
                break;
            }
        }
    }

    private async Task RunDispatchAsync(
        ProjectRunner runner,
        QueueJob job,
        string receipt,
        JsonElement data,
        CancellationToken deliveryToken)
    {
        try
        {
            await ProcessAsync(runner, job, receipt, data, deliveryToken);
        }
        catch (OperationCanceledException) when (deliveryToken.IsCancellationRequested)
        {
            var released = await _jobs.ReleaseAsync(runner.ProjectId, Queue, job.Id, new ReleaseJobRequest(receipt, 0), CancellationToken.None);
            LogIfTransitionFailed(runner.ProjectId, job.Id, "pending", released);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogDeliveryException(_log, runner.ProjectId, job.Id, ex);
            runner.RecordFailure(_clock.GetUtcNow());
            var settled = job.Attempts < MaxAttempts
                ? await _jobs.ReleaseAsync(runner.ProjectId, Queue, job.Id, new ReleaseJobRequest(receipt, BackoffSeconds(job.Attempts, null)), CancellationToken.None)
                : await _jobs.FailAsync(runner.ProjectId, Queue, job.Id, receipt, CancellationToken.None);
            LogIfTransitionFailed(runner.ProjectId, job.Id, job.Attempts < MaxAttempts ? "pending" : "failed", settled);
        }
        finally
        {
            runner.ReleaseSlot();
            _globalConcurrency.Release();
            if (Volatile.Read(ref _closed) == 0)
            {
                Nudge();
            }
        }
    }

    private async ValueTask ProcessAsync(
        ProjectRunner runner,
        QueueJob job,
        string receipt,
        JsonElement data,
        CancellationToken deliveryToken)
    {
        var mail = Open(job, data);
        if (mail is null || job.Attempts > MaxAttempts)
        {
            var failed = await _jobs.FailAsync(runner.ProjectId, Queue, job.Id, receipt, CancellationToken.None);
            LogIfTransitionFailed(runner.ProjectId, job.Id, "failed", failed);
            return;
        }

        var sendOutcome = await runner.Transport.SendAsync(mail, deliveryToken);
        var now = _clock.GetUtcNow();
        (string target, QueueOutcome result) = sendOutcome switch
        {
            MailSent => ("completed", await RecordAndCompleteAsync(runner, job.Id, receipt)),
            MailAcceptanceUnconfirmed => ("unconfirmed", await RecordAndUnconfirmAsync(runner, now, job.Id, receipt)),
            MailTransientFailure transient when job.Attempts < MaxAttempts =>
                ("pending", await RecordAndReleaseAsync(runner, now, job.Id, receipt, BackoffSeconds(job.Attempts, transient.RetryAfter))),
            MailTransientFailure => ("failed", await RecordAndFailAsync(runner, now, job.Id, receipt, providerSide: true)),
            MailRejected rejected => ("failed", await RecordAndFailAsync(runner, now, job.Id, receipt, rejected.ProviderSide)),
            MailDisabled => ("failed", await RecordAndFailAsync(runner, now, job.Id, receipt, providerSide: true)),
        };
        LogIfTransitionFailed(runner.ProjectId, job.Id, target, result);
    }

    private ValueTask<QueueOutcome> RecordAndCompleteAsync(ProjectRunner runner, string jobId, string receipt)
    {
        runner.RecordSuccess();
        return _jobs.CompleteAsync(runner.ProjectId, Queue, jobId, new CompleteJobRequest(receipt), CancellationToken.None);
    }

    private ValueTask<QueueOutcome> RecordAndUnconfirmAsync(ProjectRunner runner, DateTimeOffset now, string jobId, string receipt)
    {
        runner.RecordFailure(now);
        return _jobs.UnconfirmedAsync(runner.ProjectId, jobId, receipt, CancellationToken.None);
    }

    private ValueTask<QueueOutcome> RecordAndReleaseAsync(ProjectRunner runner, DateTimeOffset now, string jobId, string receipt, int delaySeconds)
    {
        runner.RecordFailure(now);
        return _jobs.ReleaseAsync(runner.ProjectId, Queue, jobId, new ReleaseJobRequest(receipt, delaySeconds), CancellationToken.None);
    }

    private ValueTask<QueueOutcome> RecordAndFailAsync(ProjectRunner runner, DateTimeOffset now, string jobId, string receipt, bool providerSide)
    {
        if (providerSide)
        {
            runner.RecordFailure(now);
        }
        else
        {
            runner.RecordSuccess();
        }
        return _jobs.FailAsync(runner.ProjectId, Queue, jobId, receipt, CancellationToken.None);
    }

    private void LogIfTransitionFailed(string projectId, string jobId, string targetStatus, QueueOutcome outcome)
    {
        if (outcome is QueueFailure failure)
        {
            LogTransitionFailure(_log, projectId, jobId, targetStatus, failure.Status, failure.Code);
        }
    }

    private async Task PruneIfDueAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (now < _nextPruneAt)
        {
            return;
        }

        _nextPruneAt = now + PruneInterval;
        for (var batch = 0; batch < MaxPruneBatchesPerPass; batch++)
        {
            var removed = await _jobs.PruneExpiredAsync(ct);
            if (removed == 0)
            {
                break;
            }
        }
    }

    private void Nudge() => _wakeup.Writer.TryWrite(true);

    private void Track(Task task)
    {
        lock (_inFlightGate)
        {
            _dispatches.Add(task);
        }

        _ = task.ContinueWith(static (completed, state) =>
        {
            var self = (ProjectMail)state!;
            lock (self._inFlightGate)
            {
                self._dispatches.Remove(completed);
            }
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private int PendingDispatchCount()
    {
        lock (_inFlightGate)
        {
            return _dispatches.Count;
        }
    }

    [LoggerMessage(EventId = 2160, Level = LogLevel.Warning, Message = "Project email lease failed for project {ProjectId}: {Status} {Code}")]
    private static partial void LogLeaseFailure(ILogger logger, string projectId, int status, string code);

    [LoggerMessage(EventId = 2161, Level = LogLevel.Warning, Message = "Project email transition to {TargetStatus} failed for project {ProjectId} job {JobId}: {Status} {Code}")]
    private static partial void LogTransitionFailure(ILogger logger, string projectId, string jobId, string targetStatus, int status, string code);

    [LoggerMessage(EventId = 2162, Level = LogLevel.Error, Message = "Project email delivery crashed for project {ProjectId} job {JobId}")]
    private static partial void LogDeliveryException(ILogger logger, string projectId, string jobId, Exception exception);

    [LoggerMessage(EventId = 2163, Level = LogLevel.Error, Message = "Project email scheduler pass failed")]
    private static partial void LogLoopException(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2164, Level = LogLevel.Information, Message = "Draining {Count} in-flight project email deliveries")]
    private static partial void LogDraining(ILogger logger, int count);

    [LoggerMessage(EventId = 2165, Level = LogLevel.Warning, Message = "Project email shutdown drain finished with {Count} deliveries still active; cancelling pre-DATA work")]
    private static partial void LogDrainIncomplete(ILogger logger, int count);
}
