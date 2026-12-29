using TerraScale.Functions.Hosting;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runner;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public sealed class FunctionEngines(IServiceProvider services, TimeProvider time) : IDisposable
{
    public const int MaxConcurrentHostCalls = 10;

    private readonly Lock gate = new();
    private readonly Dictionary<FunctionLanguage, IFunctionEngine> engines = [];

    public IFunctionEngine? For(FunctionLanguage language)
    {
        if (services.GetService(typeof(IRunnerPool)) is not IRunnerPool pool)
        {
            return null;
        }

        lock (gate)
        {
            if (!engines.TryGetValue(language, out var engine))
            {
                engine = new RunnerFunctionEngine(
                    language,
                    new FunctionEngineDescription(MaxConcurrentHostCalls, "runner", "runner", false, BuildIdentity.Current),
                    pool,
                    time);
                engines[language] = engine;
            }

            return engine;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var engine in engines.Values)
            {
                engine.Dispose();
            }

            engines.Clear();
        }
    }
}

public static class FunctionBudgets
{
    public const long MaxRequestBytes = 6 * 1024 * 1024;

    public static bool Paid(string plan) => plan is "pro" or "enterprise" or "scale" or "platform";

    public static FunctionBudget Interactive(string plan) => new(
        TimeSpan.FromSeconds(30),
        Paid(plan) ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1),
        plan is "enterprise" or "platform" ? 128L * 1024 * 1024 : 64L * 1024 * 1024,
        1024 * 1024,
        MaxRequestBytes,
        Paid(plan) ? 10_000 : 1_000,
        FunctionEngines.MaxConcurrentHostCalls,
        256,
        2048,
        TimeSpan.FromSeconds(20));

    public static FunctionBudget Prepare { get; } = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(10),
        128L * 1024 * 1024,
        1024 * 1024,
        MaxRequestBytes,
        0,
        1,
        0,
        0,
        TimeSpan.FromSeconds(20));
}
