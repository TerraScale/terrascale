using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Hosting.Abuse;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal enum AppServing
{
    Allowed,
    Disabled,
    Suspended,
    Unavailable,
}

internal sealed class AppServingGate : IDisposable
{
    private const int MaxEntries = 4096;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private readonly record struct Entry(bool Enabled, long Expires, long Epoch);
    private readonly PlatformProductAccess _access;
    private readonly AppSuspensionStore _suspensions;
    private readonly TimeProvider _time;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private long _epoch;

    public AppServingGate(
        PlatformProductAccess access,
        TimeProvider time,
        DocumentEngine engine,
        AppSuspensionStore suspensions)
    {
        _access = access;
        _time = time;
        _suspensions = suspensions;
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
            && batch.Entries.Any(static entry => entry.Collection is FeatureGateStore.Collection
                or SystemStore.ProjectsCol
                or SystemStore.UsersCol
                or AppSuspensionStore.Collection))
        {
            Interlocked.Increment(ref _epoch);
        }
    }

    internal IDisposable Watch(AppKey key, HttpContext context) =>
        _suspensions.Subscribe(change =>
        {
            if (change.Suspended && change.ProjectId == key.ProjectId && (change.AppName is null || change.AppName == key.Name))
            {
                context.Abort();
            }
        });

    private async ValueTask<AppServing> CheckFeatureAsync(string projectId, CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _epoch);
        var now = _time.GetTimestamp();
        if (_entries.TryGetValue(projectId, out var entry) && epoch == entry.Epoch && now < entry.Expires)
        {
            return entry.Enabled ? AppServing.Allowed : AppServing.Disabled;
        }

        return await LoadAsync(epoch, projectId, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<AppServing> CheckAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await _suspensions.CheckAppAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppIsSuspended => AppServing.Suspended,
            AppSuspensionStorageError => AppServing.Unavailable,
            AppNotSuspended => await CheckFeatureAsync(key.ProjectId, cancellationToken).ConfigureAwait(false),
        };
    }

    internal async ValueTask<AppServing> CheckAsync(string projectId, CancellationToken cancellationToken) =>
        await _suspensions.CheckProjectAsync(projectId, cancellationToken).ConfigureAwait(false) switch
        {
            AppIsSuspended => AppServing.Suspended,
            AppSuspensionStorageError => AppServing.Unavailable,
            AppNotSuspended => await CheckFeatureAsync(projectId, cancellationToken).ConfigureAwait(false),
        };

    private async ValueTask<AppServing> LoadAsync(long epoch, string projectId, CancellationToken cancellationToken)
    {
        bool? decision = await _access.CheckProjectAsync(projectId, PlatformFeatures.Apps, cancellationToken).ConfigureAwait(false) switch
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

    internal static Task RejectAsync(HttpContext context, AppServing serving) => serving switch
    {
        AppServing.Suspended => AppSuspensionPage.WriteAsync(context, context.RequestAborted),
        AppServing.Disabled => PlatformFeatures.Disabled().ExecuteAsync(context),
        _ => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Feature availability could not be checked.").ExecuteAsync(context),
    };
}
