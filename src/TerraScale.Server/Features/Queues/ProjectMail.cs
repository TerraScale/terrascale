using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Queues;

public sealed record ProjectEmailRequest(string Key, string To, string Subject, string Text, int DelaySeconds = 0);

public sealed partial class ProjectMail : BackgroundService
{
    public const string Queue = "ts-email";
    private const int MaxAttempts = 5;
    private readonly QueueStore _jobs;
    private readonly TimeProvider _clock;
    private readonly MailSeal _seal;
    private readonly ILogger<ProjectMail> _log;
    private readonly Dictionary<string, IMailTransport> _senders;
    private readonly QueueAuthority _authority;

    public ProjectMail(QueueStore jobs, ServerConfig server, QueueAuthority authority, TimeProvider clock, ILoggerFactory logs)
    {
        ArgumentNullException.ThrowIfNull(server);
        _jobs = jobs;
        _clock = clock;
        _seal = new MailSeal(server.MasterKey);
        _log = logs.CreateLogger<ProjectMail>();
        _authority = authority;
        _senders = LoadSenders(server.IsLocalDev, clock, logs);
    }

    internal ValueTask<QueueOutcome> EnqueueAsync(string projectId, string ownerId, ProjectEmailRequest request, CancellationToken ct)
    {
        if (!_senders.ContainsKey(projectId))
        {
            return ValueTask.FromResult<QueueOutcome>(new QueueFailure(503, "project_email_unavailable",
                "An operator must configure a separate mail sender for this project."));
        }

        if (!QueueStore.ValidKey(request.Key) || MailHeaders.ValidateAddress(request.To) is not null
            || string.IsNullOrWhiteSpace(request.Subject) || MailHeaders.ValidateText(request.Subject) is not null
            || string.IsNullOrWhiteSpace(request.Text) || request.Text.Contains('\0')
            || Encoding.UTF8.GetByteCount(request.Text) > 8192)
        {
            return ValueTask.FromResult<QueueOutcome>(new QueueFailure(400, "invalid_email",
                "Supply an idempotency key, one recipient, a subject and up to 8192 bytes of plain text."));
        }

        var id = QueueStore.IdFor(projectId, Queue, request.Key);
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, ServerJson.Options)));
        var content = Encoding.UTF8.GetBytes(string.Join('\0', request.To, request.Subject, request.Text));
        var envelope = JsonSerializer.SerializeToElement(_seal.Seal(id, CryptoService.Base64UrlEncode(content), ""), ServerJson.Options);
        CryptographicOperations.ZeroMemory(content);
        return _jobs.EnqueueAsync(projectId, ownerId, Queue,
            new EnqueueJobRequest(request.Key, envelope, request.DelaySeconds), digest, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_senders.Count == 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _clock);
        var options = new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 4 };
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (_authority.Local)
            {
                await Parallel.ForEachAsync(_senders, options, async (entry, ct) =>
                {
                    var leased = await _jobs.LeaseAsync(entry.Key, Queue, new LeaseJobRequest(60), ct);
                    var outcome = leased switch
                    {
                        JobLease { Job: { } job, Receipt: { } receipt, Payload: { } data } =>
                            await ProcessAsync(entry.Key, entry.Value, job, receipt, data, ct),
                        JobLease => true,
                        QueueFailure or QueueJob => false,
                    };
                    if (!outcome)
                    {
                        LogQueueFailure(_log);
                    }
                });
            }
        }
    }

    private async ValueTask<bool> ProcessAsync(string project, IMailTransport sender, QueueJob job, string receipt,
        JsonElement data, CancellationToken ct)
    {
        var mail = Open(job, data);
        var result = mail is null || job.Attempts > MaxAttempts
            ? await _jobs.FailAsync(project, Queue, job.Id, receipt, ct)
            : await sender.SendAsync(mail, ct) switch
            {
                MailSent => await _jobs.CompleteAsync(project, Queue, job.Id, new CompleteJobRequest(receipt), ct),
                MailTransientFailure when job.Attempts < MaxAttempts => await _jobs.ReleaseAsync(project, Queue, job.Id,
                    new ReleaseJobRequest(receipt, 15 << (job.Attempts - 1)), ct),
                MailTransientFailure or MailRejected or MailDisabled => await _jobs.FailAsync(project, Queue, job.Id, receipt, ct),
            };
        return result switch
        {
            QueueJob => true,
            JobLease or QueueFailure => false,
        };
    }

    private OutgoingMail? Open(QueueJob job, JsonElement data)
    {
        try
        {
            var envelope = data.Deserialize<SealedMailBody>(ServerJson.Options);
            if (string.IsNullOrEmpty(envelope.Envelope))
            {
                return null;
            }
            var encoded = _seal.Open(job.Id, envelope) switch
            {
                OpenedMailBody body => body.Text,
                MailUnopenable => null,
            };
            if (encoded is null || !CryptoService.TryBase64UrlDecode(encoded, out var content))
            {
                return null;
            }
            var letter = Encoding.UTF8.GetString(content).Split('\0');
            CryptographicOperations.ZeroMemory(content);
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(job.Id)));
            return letter is [var to, var subject, var text]
                ? new OutgoingMail(to, subject, text, HtmlEncoder.Default.Encode(text), IdempotencyKey: key)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 2160, Level = LogLevel.Warning, Message = "A project email queue operation could not be confirmed.")]
    private static partial void LogQueueFailure(ILogger logger);
}
