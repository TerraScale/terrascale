using System.Buffers;
using System.Text;
using ZLogger;

namespace TerraScale.Logging;

internal sealed class TerraScaleLogProcessor(TerraScaleLogFormatter formatter, TextWriter? output) : IAsyncLogProcessor
{
    public void Post(IZLoggerEntry log)
    {
        try
        {
            formatter.Format(log, this, static (bytes, processor) => processor.Write(bytes));
        }
        finally
        {
            log.Return();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await (output ?? Console.Out).FlushAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bytes.Length));
        try
        {
            var count = Encoding.UTF8.GetChars(bytes, chars);
            (output ?? Console.Out).Write(chars.AsSpan(0, count));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }
}
