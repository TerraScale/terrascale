namespace TerraScale.Functions.Runtime;

public interface IFunctionHost
{
    ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken);

    void Log(FunctionLogLine line);

    DateTimeOffset Now();

    void Random(Span<byte> destination);
}

public readonly union HostCallResult(HostCallAnswer, HostCallRefused);

public sealed record HostCallAnswer(ReadOnlyMemory<byte> Json);

public sealed record HostCallRefused(bool LimitExceeded, string Kind, string Message);
