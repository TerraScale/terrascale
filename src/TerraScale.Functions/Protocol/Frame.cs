using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Protocol;

public enum FrameKind : ushort
{
    Hello = 1,
    Spawn = 2,
    Spawned = 3,
    Exited = 4,
    Ready = 5,
    Load = 6,
    Prepare = 7,
    Prepared = 8,
    Run = 9,
    HostCall = 10,
    HostReply = 11,
    Log = 12,
    Done = 13,
    Cancel = 14,
    Measured = 15,
    Canary = 16,
    CanaryResult = 17,
    Status = 18,
    Stop = 19,
    Retiring = 20,
    Limits = 21,
}

public sealed record Frame(FrameKind Kind, uint Runner, long Id, ReadOnlyMemory<byte> Header, ReadOnlyMemory<byte> Payload)
{
    public static Frame Create<T>(FrameKind kind, uint runner, long id, T header, ReadOnlyMemory<byte> payload = default) =>
        new(kind, runner, id, JsonSerializer.SerializeToUtf8Bytes(header, FunctionsJson.Options), payload);

    public Frame WithRunner(uint runner) => this with { Runner = runner };

    public FrameHeader<T> Read<T>()
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Header.Span, FunctionsJson.Options) is { } value
                ? new FrameHeaderValue<T>(value)
                : new FrameViolation($"{Kind} header is empty");
        }
        catch (JsonException error)
        {
            return new FrameViolation($"{Kind} header is not valid: {error.Message}");
        }
    }
}

public readonly union FrameHeader<T>(FrameHeaderValue<T>, FrameViolation)
    where T : class;

public sealed record FrameHeaderValue<T>(T Value)
    where T : class;

public readonly union FrameRead(Frame, FrameClosed, FrameViolation);

public sealed record FrameClosed;

public sealed record FrameViolation(string Reason);

public static class FrameLimits
{
    public const int ProtocolVersion = 1;
    public const int PrefixBytes = 24;
    public const int MaxRunnerThreads = 64;
    public const int SystemCallSignalExit = 159;
    public const int MaxHeaderBytes = 256 * 1024;
    public const int MaxJavaScriptCodeBytes = 10 * 1024 * 1024;
    public const int MaxCSharpCodeBytes = 30 * 1024 * 1024;
    public const int MaxLineMapBytes = 16 * 1024 * 1024;
    public const int MaxArtifactParts = 256;
    public const int MaxMessageBytes = 8 * 1024 * 1024;

    public static int MaxCodeBytes(FunctionLanguage language) => language switch
    {
        FunctionLanguage.JavaScript => MaxJavaScriptCodeBytes,
        FunctionLanguage.CSharp => MaxCSharpCodeBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(language)),
    };

    public static int MaxBodyBytes(FrameKind kind) => kind switch
    {
        FrameKind.Load => MaxHeaderBytes + MaxCSharpCodeBytes + MaxLineMapBytes,
        FrameKind.Run or FrameKind.Done or FrameKind.HostCall or FrameKind.HostReply or FrameKind.Prepared => MaxHeaderBytes + MaxMessageBytes,
        FrameKind.Log => 64 * 1024,
        FrameKind.Hello or FrameKind.Spawn or FrameKind.Spawned or FrameKind.Exited or FrameKind.Ready or FrameKind.Prepare
            or FrameKind.Cancel or FrameKind.Measured or FrameKind.Canary or FrameKind.CanaryResult or FrameKind.Status
            or FrameKind.Stop or FrameKind.Retiring or FrameKind.Limits => MaxHeaderBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
