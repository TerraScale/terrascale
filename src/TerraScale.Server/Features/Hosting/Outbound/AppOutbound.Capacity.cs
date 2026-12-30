using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Outbound;

public sealed partial class AppOutbound
{
    private const int MaxClients = 512;
    private const int MaxRequests = 2048;
    private readonly ITimer sweep;
    private int requests;

    private bool TryEnter(AppKey key)
    {
        lock (poolLock)
        {
            var count = appGates.GetValueOrDefault(key);
            if (disposed || requests >= MaxRequests || count >= maxConcurrentPerApp)
            {
                return false;
            }

            appGates[key] = count + 1;
            requests++;
            return true;
        }
    }

    private void Leave(AppKey key)
    {
        lock (poolLock)
        {
            requests--;
            if (appGates[key] == 1)
            {
                appGates.Remove(key);
            }
            else
            {
                appGates[key]--;
            }
        }
    }

    private bool MakeRoom()
    {
        if (defaultPools.Count + certPools.Count < MaxClients)
        {
            return true;
        }

        var oldest = defaultPools.Values.Concat(certPools.Values).Where(entry => entry.Idle).MinBy(entry => entry.LastUse);
        if (oldest is null)
        {
            return false;
        }

        if (!RemoveEntry(defaultPools, oldest))
        {
            RemoveEntry(certPools, oldest);
        }
        return true;
    }

    private static bool RemoveEntry<TKey>(Dictionary<TKey, HandlerEntry> entries, HandlerEntry target) where TKey : notnull
    {
        foreach (var (key, entry) in entries)
        {
            if (entry == target)
            {
                entries.Remove(key);
                if (entry.MarkRetired())
                {
                    entry.DisposeUnderlying();
                }
                return true;
            }
        }
        return false;
    }

    private void TrimIdle()
    {
        lock (poolLock)
        {
            if (disposed)
            {
                return;
            }

            var now = timeProvider.GetTimestamp();
            Trim(defaultPools);
            Trim(certPools);

            void Trim<TKey>(Dictionary<TKey, HandlerEntry> entries) where TKey : notnull
            {
                foreach (var (key, entry) in entries)
                {
                    if (entry.Idle && timeProvider.GetElapsedTime(entry.LastUse, now) >= TimeSpan.FromMinutes(2))
                    {
                        entries.Remove(key);
                        if (entry.MarkRetired())
                        {
                            entry.DisposeUnderlying();
                        }
                    }
                }
            }
        }
    }
}
