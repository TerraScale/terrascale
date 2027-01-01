using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

public sealed class DiskPace(TimeProvider timeProvider)
{
    public const int StepBytes = 1024 * 1024;

    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(2);

    private long _turnStarted = timeProvider.GetTimestamp();
    private long _unsynced;

    public async ValueTask WroteAsync(SafeFileHandle file, long bytes, CancellationToken cancellationToken)
    {
        _unsynced += bytes;
        if (_unsynced < StepBytes)
        {
            return;
        }

        RandomAccess.FlushToDisk(file);
        _unsynced = 0;
        var spent = timeProvider.GetElapsedTime(_turnStarted);
        await Task.Delay(spent < LongestPause ? spent : LongestPause, timeProvider, cancellationToken).ConfigureAwait(false);
        _turnStarted = timeProvider.GetTimestamp();
    }
}
