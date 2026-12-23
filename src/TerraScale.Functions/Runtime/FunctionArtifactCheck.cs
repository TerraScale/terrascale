namespace TerraScale.Functions.Runtime;

public interface IFunctionArtifactCheck
{
    FunctionLanguage Language { get; }

    ValueTask<FunctionArtifactCheckOutcome> CheckAsync(FunctionArtifact artifact, CancellationToken cancellationToken);
}

public readonly union FunctionArtifactCheckOutcome(FunctionArtifactAccepted, FunctionBuildFailed, FunctionCheckUnavailable);

public sealed record FunctionArtifactAccepted;

public sealed record FunctionCheckUnavailable(string Reason, TimeSpan RetryAfter);

public sealed class FunctionArtifactChecks(IEnumerable<IFunctionArtifactCheck> checks)
{
    private readonly IReadOnlyList<IFunctionArtifactCheck> registered = [.. checks];

    public IReadOnlyList<IFunctionArtifactCheck> For(FunctionLanguage language) => [.. registered.Where(check => check.Language == language)];
}
