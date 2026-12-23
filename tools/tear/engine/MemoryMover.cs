using System.Buffers;
using System.Diagnostics;
using System.Runtime;

namespace TerraScale.TearHost;

public sealed class MemoryMover : IDisposable
{
    private const int KeptSmall = 4096;
    private const int KeptLarge = 16;

    private readonly Thread _thread;
    private volatile bool _stopped;

    public MemoryMover()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "memory-mover" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stopped = true;
        _thread.Join();
    }

    private void Run()
    {
        var small = new byte[KeptSmall][];
        var large = new byte[KeptLarge][];
        var watch = new Stopwatch();
        while (!_stopped)
        {
            for (var i = 0; i < KeptSmall / 2; i++)
            {
                small[Random.Shared.Next(KeptSmall)] = Filled(Random.Shared.Next(16, 1024));
            }

            for (var i = 0; i < KeptLarge * 2; i++)
            {
                large[Random.Shared.Next(KeptLarge)] = Filled(Random.Shared.Next(16_384, 262_144));
            }

            watch.Restart();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            Thread.Sleep((int)watch.ElapsedMilliseconds + 1);
        }
    }

    public static void DropPooledArrays()
    {
        for (var length = 16_384; length <= 524_288; length *= 2)
        {
            for (var i = 0; i < 8; i++)
            {
                _ = ArrayPool<byte>.Shared.Rent(length);
            }
        }
    }

    private static byte[] Filled(int length)
    {
        var block = GC.AllocateUninitializedArray<byte>(length);
        block.AsSpan().Fill((byte)'#');
        return block;
    }
}
