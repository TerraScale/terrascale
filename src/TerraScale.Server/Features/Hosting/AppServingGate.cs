using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal enum AppServing
{
    Allowed,
    Disabled,
    Unavailable,
}

internal sealed class AppServingGate : IDisposable
{
    private const int MaxEntries = 4096;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private readonly record struct Entry(bool Enabled, long Expires, long Epoch);
    private readonly PlatformProductAccess _access;
    private readonly TimeProvider _time;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private long _epoch;

    public AppServingGate(PlatformProductAccess access, TimeProvider time, DocumentEngine engine)
    {
        _access = access;
        _time = time;
        _local = engine.AddLocalCommitListener(Changed);
        _remote = engine.AddRemoteApplyListener(Changed);
    }

    public void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
    }

    private void Changed(CommittedOpBatch batch)
    {
        if ((batch.DatabaseKey == SystemStore.SystemDb || batch.DatabaseKey == SystemStore.AuthDb)
            && batch.Entries.Any(static entry => entry.Collection is FeatureGateStore.Collection or SystemStore.ProjectsCol or SystemStore.UsersCol))
        {
            Interlocked.Increment(ref _epoch);
        }
    }

    internal ValueTask<AppServing> CheckAsync(string projectId, CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _epoch);
        var now = _time.GetTimestamp();
        if (_entries.TryGetValue(projectId, out var entry) && epoch == entry.Epoch && now < entry.Expires)
        {
            return ValueTask.FromResult(entry.Enabled ? AppServing.Allowed : AppServing.Disabled);
        }
        return LoadAsync(epoch, projectId, cancellationToken);
    }

    private async ValueTask<AppServing> LoadAsync(long epoch, string projectId, CancellationToken cancellationToken)
    {
        bool? decision = await _access.CheckProjectAsync(projectId, PlatformFeatures.Apps, cancellationToken) switch
        {
            PlatformFeatureEnabled => true,
            PlatformFeatureDisabled => false,
            SystemStorageError => null,
        };
        if (decision is not { } enabled)
        {
            return AppServing.Unavailable;
        }
        if (_entries.Count >= MaxEntries)
        {
            _entries.Clear();
        }
        _entries[projectId] = new Entry(enabled, _time.GetTimestamp() + (long)(Lifetime.TotalSeconds * _time.TimestampFrequency), epoch);
        return enabled ? AppServing.Allowed : AppServing.Disabled;
    }

    internal static Task RejectAsync(HttpContext context, AppServing serving) => (serving switch
    {
        AppServing.Disabled => PlatformFeatures.Disabled(),
        _ => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Feature availability could not be checked."),
    }).ExecuteAsync(context);
}
