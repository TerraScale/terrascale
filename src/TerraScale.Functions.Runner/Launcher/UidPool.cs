namespace TerraScale.Functions.Runner.Launcher;

internal sealed class UidPool(int first, int count, Func<int, bool> occupied)
{
    public const int DefaultFirst = 200_000;
    public const int DefaultCount = 65_536;

    private readonly Lock gate = new();
    private readonly HashSet<int> inUse = [];
    private int cursor;
    private bool wrapped;

    public int Take()
    {
        lock (gate)
        {
            for (var step = 0; step < count; step++)
            {
                var offset = (cursor + step) % count;
                if (offset == 0 && cursor + step > 0)
                {
                    wrapped = true;
                }

                if (!inUse.Contains(first + offset) && !(wrapped && occupied(first + offset)))
                {
                    _ = inUse.Add(first + offset);
                    cursor = (offset + 1) % count;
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
