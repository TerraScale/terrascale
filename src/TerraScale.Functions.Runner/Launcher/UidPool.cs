namespace TerraScale.Functions.Runner.Launcher;

internal sealed class UidPool(int first, int count)
{
    private readonly Lock gate = new();
    private readonly HashSet<int> inUse = [];

    public int Take()
    {
        lock (gate)
        {
            for (var offset = 0; offset < count; offset++)
            {
                if (inUse.Add(first + offset))
                {
                    return first + offset;
                }
            }

            return 0;
        }
    }

    public void Release(int uid)
    {
        if (uid == 0)
        {
            return;
        }

        lock (gate)
        {
            _ = inUse.Remove(uid);
        }
    }
}
