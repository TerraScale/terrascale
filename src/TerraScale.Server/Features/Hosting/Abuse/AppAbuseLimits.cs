namespace TerraScale.Server.Features.Hosting.Abuse;

public sealed record AppAbusePlanQuotas(
    int OutboundConcurrentPerProject,
    int OutboundRequestsPerMinutePerProject,
    int LogLinesPerMinutePerProject,
    int UploadsPerMinutePerProject,
    long UploadBytesPerMinutePerProject);

internal sealed record AppQuotaRefusal(string Limit, int RetryAfter)
{
    internal string Message => $"{Limit} reached on this server. Retry in {RetryAfter} seconds.";
}

public sealed class AppAbuseLimits(TimeProvider time)
{
    private sealed class Usage(long expires)
    {
        public readonly long Expires = expires;
        public int InFlight;
        public int Outbound;
        public int Logs;
        public int Uploads;
        public long Bytes;
    }

    private readonly Dictionary<(bool Account, string Id), Usage> _usage = [];
    private readonly Lock _gate = new();
    private long _nextSweep;

    public static AppAbusePlanQuotas ForPlan(string? slug)
    {
        var factor = slug switch
        {
            "platform" => 0,
            "scale" or "enterprise" => 100,
            "pro" => 20,
            "hobby" => 4,
            _ => 1,
        };
        return new AppAbusePlanQuotas(16 * factor, 300 * factor, 1200 * factor, 30 * factor, 256L * 1024 * 1024 * factor);
    }

    public bool TryAcquireOutbound(string projectId, string ownerId, AppAbusePlanQuotas quotas) =>
        AcquireOutbound(projectId, ownerId, quotas) is null;

    internal AppQuotaRefusal? AcquireOutbound(string projectId, string ownerId, AppAbusePlanQuotas quotas)
    {
        ArgumentNullException.ThrowIfNull(quotas);
        if (quotas.OutboundRequestsPerMinutePerProject == 0)
        {
            return null;
        }

        lock (_gate)
        {
            var (project, account) = Resolve(projectId, ownerId);
            if (Math.Max(project.InFlight, account.InFlight) >= quotas.OutboundConcurrentPerProject)
            {
                return new AppQuotaRefusal("Concurrent outbound request limit", 1);
            }

            if (Math.Max(project.Outbound, account.Outbound) >= quotas.OutboundRequestsPerMinutePerProject)
            {
                return Refuse("Outbound requests per minute limit", project, account, quotas.OutboundRequestsPerMinutePerProject, project.Outbound, account.Outbound);
            }

            project.InFlight++;
            account.InFlight++;
            project.Outbound++;
            account.Outbound++;
            return null;
        }
    }

    public void ReleaseOutbound(string projectId, string ownerId)
    {
        lock (_gate)
        {
            var (project, account) = Resolve(projectId, ownerId);
            if (project.InFlight > 0 && account.InFlight > 0)
            {
                project.InFlight--;
                account.InFlight--;
            }
        }
    }

    public bool TryConsumeLogLine(string projectId, string ownerId, AppAbusePlanQuotas quotas)
    {
        ArgumentNullException.ThrowIfNull(quotas);
        if (quotas.LogLinesPerMinutePerProject == 0)
        {
            return true;
        }

        lock (_gate)
        {
            var (project, account) = Resolve(projectId, ownerId);
            if (Math.Max(project.Logs, account.Logs) >= quotas.LogLinesPerMinutePerProject)
            {
                return false;
            }

            project.Logs++;
            account.Logs++;
            return true;
        }
    }

    public bool TryConsumeUpload(string projectId, string ownerId, long bytes, AppAbusePlanQuotas quotas) =>
        ConsumeUpload(projectId, ownerId, bytes, quotas) is null;

    internal AppQuotaRefusal? ConsumeUpload(string projectId, string ownerId, long bytes, AppAbusePlanQuotas quotas)
    {
        ArgumentNullException.ThrowIfNull(quotas);
        if (bytes < 0)
        {
            return new AppQuotaRefusal("Invalid upload size", 1);
        }

        if (quotas.UploadsPerMinutePerProject == 0)
        {
            return null;
        }

        lock (_gate)
        {
            var (project, account) = Resolve(projectId, ownerId);
            if (Math.Max(project.Uploads, account.Uploads) >= quotas.UploadsPerMinutePerProject)
            {
                return Refuse("Uploads per minute limit", project, account, quotas.UploadsPerMinutePerProject, project.Uploads, account.Uploads);
            }

            if (bytes > quotas.UploadBytesPerMinutePerProject - Math.Max(project.Bytes, account.Bytes))
            {
                return Refuse("Upload bytes per minute limit", project, account, quotas.UploadBytesPerMinutePerProject - bytes + 1, project.Bytes, account.Bytes);
            }

            project.Uploads++;
            account.Uploads++;
            project.Bytes += bytes;
            account.Bytes += bytes;
            return null;
        }
    }

    private AppQuotaRefusal Refuse(string limit, Usage project, Usage account, long threshold, long projectCount, long accountCount)
    {
        var reset = Math.Max(projectCount >= threshold ? project.Expires : long.MinValue, accountCount >= threshold ? account.Expires : long.MinValue);
        var seconds = time.GetElapsedTime(time.GetTimestamp(), reset).TotalSeconds;
        return new AppQuotaRefusal(limit, Math.Max(1, (int)Math.Ceiling(seconds)));
    }

    private (Usage Project, Usage Account) Resolve(string projectId, string ownerId)
    {
        var now = time.GetTimestamp();
        var expires = now + time.TimestampFrequency * 60;
        if (now >= _nextSweep)
        {
            _nextSweep = expires;
            foreach (var pair in _usage)
            {
                if (pair.Value.Expires <= now && pair.Value.InFlight == 0)
                {
                    _usage.Remove(pair.Key);
                }
            }
        }

        return (Get((false, projectId)), Get((true, ownerId)));

        Usage Get((bool Account, string Id) key)
        {
            if (!_usage.TryGetValue(key, out var usage) || usage.Expires <= now)
            {
                usage = new Usage(expires) { InFlight = usage?.InFlight ?? 0 };
                _usage[key] = usage;
            }

            return usage;
        }
    }
}
