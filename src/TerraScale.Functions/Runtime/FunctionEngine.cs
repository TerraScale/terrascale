namespace TerraScale.Functions.Runtime;

public enum FunctionLanguage
{
    JavaScript,
    CSharp,
}

public enum FunctionArtifactRole
{
    Module,
    Dependency,
    LineMap,
}

public sealed record FunctionArtifactPart(string Name, FunctionArtifactRole Role, ReadOnlyMemory<byte> Bytes, string Sha256);

public sealed record FunctionArtifact(
    FunctionLanguage Language,
    IReadOnlyList<FunctionArtifactPart> Parts,
    string Sha256,
    IReadOnlyList<string> Exports)
{
    public IReadOnlySet<string> VerifiedPackageSha256 { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public FunctionArtifactPart? Module => Parts.FirstOrDefault(static part => part.Role == FunctionArtifactRole.Module);

    public FunctionArtifactPart? LineMap => Parts.FirstOrDefault(static part => part.Role == FunctionArtifactRole.LineMap);

    public static string RoleName(FunctionArtifactRole role) => role switch
    {
        FunctionArtifactRole.Module => "module",
        FunctionArtifactRole.Dependency => "dependency",
        FunctionArtifactRole.LineMap => "linemap",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    public static string CanonicalSha256(IEnumerable<FunctionArtifactPart> parts)
    {
        var lines = new System.Text.StringBuilder();
        foreach (var part in parts.OrderBy(static part => part.Role).ThenBy(static part => part.Name, StringComparer.Ordinal))
        {
            _ = lines.Append(RoleName(part.Role)).Append('\n').Append(part.Name).Append('\n').Append(part.Sha256).Append('\n');
        }

        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(lines.ToString())));
    }

    public static FunctionArtifact Create(FunctionLanguage language, IReadOnlyList<FunctionArtifactPart> parts, IReadOnlyList<string> exports) =>
        new(language, parts, CanonicalSha256(parts), exports);

    public static FunctionArtifactPart Part(string name, FunctionArtifactRole role, ReadOnlyMemory<byte> bytes) =>
        new(name, role, bytes, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes.Span)));
}

public readonly union FunctionPrepareOutcome(PreparedFunction, FunctionBuildFailed, FunctionBusy, FunctionPrepareUnavailable);

public sealed record FunctionPrepareUnavailable(string Code, string Reason, TimeSpan RetryAfter)
{
    public const int MaxInARow = 3;

    public static FunctionBuildFailed RunnerFault(IReadOnlyList<FunctionPrepareUnavailable> attempts) =>
        new([new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, "runner_fault", $"the function could not be prepared {attempts.Count} times in a row: " + string.Join("; ", attempts.Select(static attempt => attempt.Code + ": " + attempt.Reason)), null)]);
}

public sealed record FunctionBuildFailed(IReadOnlyList<FunctionDiagnostic> Diagnostics);

public enum FunctionDiagnosticSeverity
{
    Error,
    Warning,
    Info,
}

public sealed record FunctionDiagnostic(FunctionDiagnosticSeverity Severity, string Code, string Message, FunctionSourceLocation? Location);

public sealed record FunctionBusy(TimeSpan RetryAfter);

public sealed record FunctionSourceLocation(string File, int Line, int Column);

public abstract class PreparedFunction : IDisposable
{
    public abstract string Sha256 { get; }

    public abstract long ApproximateBytes { get; }

    public virtual IReadOnlyList<string> Exports => [];

    public virtual ReadOnlyMemory<byte> ManifestJson => ReadOnlyMemory<byte>.Empty;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}

public interface IFunctionEngine : IDisposable
{
    FunctionLanguage Language { get; }

    string? RestartReason { get; }

    FunctionEngineDescription Describe();

    ValueTask<FunctionPrepareOutcome> PrepareAsync(FunctionArtifact artifact, string projectId, FunctionBudget budget, CancellationToken cancellationToken);

    ValueTask<FunctionRunOutcome> RunAsync(
        PreparedFunction prepared,
        FunctionInvocation invocation,
        IFunctionHost host,
        FunctionBudget budget,
        CancellationToken cancellationToken);
}

public sealed record FunctionEngineDescription(int MaxConcurrentHostCalls, string StackMapping, string MemoryMapping, bool ObservesPeakMemory, string EngineVersion);

public sealed record FunctionBudget(
    TimeSpan WallClock,
    TimeSpan Cpu,
    long MemoryBytes,
    long MaxStackBytes,
    long MaxResponseBytes,
    int MaxHostCalls,
    int MaxConcurrentHostCalls,
    int MaxLogLines,
    int MaxLogLineBytes,
    TimeSpan PrepareTime);
