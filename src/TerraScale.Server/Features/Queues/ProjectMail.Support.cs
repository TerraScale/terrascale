using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Queues;

public sealed partial class ProjectMail
{
    private JsonElement SealCompact(string id, ProjectEmailRequest request)
    {
        var plain = Encoding.UTF8.GetBytes(string.Join('\0', request.To, request.Subject, request.Text));
        var buffer = new byte[SealNonceSize + SealTagSize + plain.Length];
        try
        {
            var nonce = buffer.AsSpan(0, SealNonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(_sealKey, SealTagSize);
            aes.Encrypt(nonce, plain, buffer.AsSpan(SealNonceSize + SealTagSize), buffer.AsSpan(SealNonceSize, SealTagSize), Encoding.UTF8.GetBytes(id));
            return JsonSerializer.SerializeToElement(new CompactMailEnvelope(_sealKeyId, 2, CryptoService.Base64UrlEncode(buffer)), ServerJson.Options);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private OutgoingMail? Open(QueueJob job, JsonElement data)
    {
        try
        {
            byte[]? content = data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("v", out var version)
                && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var v)
                && v == 2
                ? OpenCompact(job.Id, data)
                : OpenLegacy(job.Id, data);
            if (content is null)
            {
                return null;
            }

            try
            {
                var letter = Encoding.UTF8.GetString(content).Split('\0');
                var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(job.Id)));
                return letter is [var to, var subject, var text]
                    ? new OutgoingMail(to, subject, text, RenderHtml(text), IdempotencyKey: key)
                    : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private byte[]? OpenCompact(string id, JsonElement data)
    {
        var envelope = data.Deserialize<CompactMailEnvelope>(ServerJson.Options);
        if (!string.Equals(envelope.KeyId, _sealKeyId, StringComparison.Ordinal)
            || string.IsNullOrEmpty(envelope.Envelope)
            || !CryptoService.TryBase64UrlDecode(envelope.Envelope, out var buffer)
            || buffer.Length < SealNonceSize + SealTagSize)
        {
            return null;
        }

        var plain = new byte[buffer.Length - SealNonceSize - SealTagSize];
        try
        {
            using var aes = new AesGcm(_sealKey, SealTagSize);
            aes.Decrypt(buffer.AsSpan(0, SealNonceSize), buffer.AsSpan(SealNonceSize + SealTagSize), buffer.AsSpan(SealNonceSize, SealTagSize), plain, Encoding.UTF8.GetBytes(id));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            return null;
        }
    }

    private byte[]? OpenLegacy(string id, JsonElement data)
    {
        var envelope = data.Deserialize<SealedMailBody>(ServerJson.Options);
        if (string.IsNullOrEmpty(envelope.Envelope))
        {
            return null;
        }

        var encoded = _legacySeal.Open(id, envelope) switch
        {
            OpenedMailBody body => body.Text,
            MailUnopenable => null,
        };
        return encoded is not null && CryptoService.TryBase64UrlDecode(encoded, out var content) ? content : null;
    }

    private static string RenderHtml(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var builder = new StringBuilder(normalized.Length + 32);
        builder.Append("<div>");
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append("<br>");
            }
            builder.Append(HtmlEncoder.Default.Encode(lines[i]));
        }
        builder.Append("</div>");
        return builder.ToString();
    }

    private static int BackoffSeconds(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter is { } hint && hint > TimeSpan.Zero)
        {
            return (int)Math.Clamp(Math.Ceiling(hint.TotalSeconds), 1, QueueStore.MaxDelaySeconds);
        }

        var index = Math.Clamp(attempt - 1, 0, RetryScheduleSeconds.Length - 1);
        var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
        return Math.Clamp((int)Math.Round(RetryScheduleSeconds[index] * jitter), 1, QueueStore.MaxDelaySeconds);
    }

    private bool TryConsumeRate(string projectId, string recipient)
    {
        var now = _clock.GetUtcNow();
        var recipientHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipient.Trim().ToLowerInvariant())));
        var recipientKey = projectId + ":" + recipientHash;
        lock (_rateGate)
        {
            if (now >= _nextRateSweepAt || _recipientRates.Count >= MaxRateBuckets)
            {
                SweepRatesLocked(now);
                _nextRateSweepAt = now + RateWindow;
            }

            var projectBucket = _projectRates.TryGetValue(projectId, out var existingProject) && existingProject.ResetAt > now
                ? existingProject
                : new RateBucket(0, now + RateWindow);
            if (projectBucket.Count >= MaxEmailsPerProjectPerMinute)
            {
                return false;
            }

            var recipientBucket = _recipientRates.TryGetValue(recipientKey, out var existingRecipient) && existingRecipient.ResetAt > now
                ? existingRecipient
                : new RateBucket(0, now + RateWindow);
            if (recipientBucket.Count >= MaxEmailsPerRecipientPerMinute)
            {
                return false;
            }

            if (_recipientRates.Count >= MaxRateBuckets && !_recipientRates.ContainsKey(recipientKey))
            {
                EvictOldestRecipientLocked();
            }

            _projectRates[projectId] = projectBucket with { Count = projectBucket.Count + 1 };
            _recipientRates[recipientKey] = recipientBucket with { Count = recipientBucket.Count + 1 };
            return true;
        }
    }

    private void SweepRatesLocked(DateTimeOffset now)
    {
        var expiredProjects = new List<string>();
        foreach (var pair in _projectRates)
        {
            if (pair.Value.ResetAt <= now)
            {
                expiredProjects.Add(pair.Key);
            }
        }
        foreach (var key in expiredProjects)
        {
            _projectRates.Remove(key);
        }

        var expiredRecipients = new List<string>();
        foreach (var pair in _recipientRates)
        {
            if (pair.Value.ResetAt <= now)
            {
                expiredRecipients.Add(pair.Key);
            }
        }
        foreach (var key in expiredRecipients)
        {
            _recipientRates.Remove(key);
        }
    }

    private void EvictOldestRecipientLocked()
    {
        string? oldestKey = null;
        var oldestReset = DateTimeOffset.MaxValue;
        foreach (var pair in _recipientRates)
        {
            if (pair.Value.ResetAt < oldestReset)
            {
                oldestReset = pair.Value.ResetAt;
                oldestKey = pair.Key;
            }
        }

        if (oldestKey is not null)
        {
            _recipientRates.Remove(oldestKey);
        }
    }

    private readonly record struct CompactMailEnvelope(string KeyId, int V, string Envelope);
    private readonly record struct RateBucket(int Count, DateTimeOffset ResetAt);

    private sealed class ProjectRunner(string projectId, IMailTransport transport)
    {
        private readonly Lock _gate = new();
        private int _inFlight;
        private int _consecutiveFailures;
        private DateTimeOffset _nextProbeAt = DateTimeOffset.MinValue;

        public string ProjectId { get; } = projectId;
        public IMailTransport Transport { get; } = transport;

        public bool TryAcquireSlot(DateTimeOffset now)
        {
            lock (_gate)
            {
                if (_inFlight >= MaxPerProjectConcurrency || now < _nextProbeAt)
                {
                    return false;
                }

                if (_consecutiveFailures >= CircuitBreakerThreshold && _inFlight > 0)
                {
                    return false;
                }

                _inFlight++;
                return true;
            }
        }

        public void ReleaseSlot()
        {
            lock (_gate)
            {
                _inFlight--;
            }
        }

        public void RecordSuccess()
        {
            lock (_gate)
            {
                _consecutiveFailures = 0;
                _nextProbeAt = DateTimeOffset.MinValue;
            }
        }

        public void RecordFailure(DateTimeOffset now)
        {
            lock (_gate)
            {
                _consecutiveFailures++;
                if (_consecutiveFailures >= CircuitBreakerThreshold)
                {
                    var shift = Math.Min(_consecutiveFailures - CircuitBreakerThreshold, 4);
                    var seconds = Math.Min(60, 5 << shift);
                    _nextProbeAt = now + TimeSpan.FromSeconds(seconds);
                }
            }
        }
    }
}
