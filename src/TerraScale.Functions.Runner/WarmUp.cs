using System.Security.Cryptography;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

internal static class WarmUp
{
    public static void Run(IFunctionEngine engine)
    {
        var payload = EngineCatalog.WarmArtifact(engine.Language);
        if (payload.IsEmpty)
        {
            return;
        }

        var artifact = FunctionArtifact.Create(engine.Language, [FunctionArtifact.Part("warm-up", FunctionArtifactRole.Module, payload)], []);
        var budget = new FunctionBudget(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), 16L << 20, 256L << 10, 64L << 10, 4, 1, 4, 256, TimeSpan.FromSeconds(5));
        try
        {
            var outcome = engine.PrepareAsync(artifact, "warm-up", budget, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (outcome is not PreparedFunction prepared)
            {
                return;
            }

            using (prepared)
            {
                var invocation = new FunctionInvocation("warm-up", "warm-up", "warm-up", "warm-up", "default", 1, 0, TimeProvider.System.GetUtcNow(), new CallEvent("{\"warm\":true}"u8.ToArray(), null), new Dictionary<string, string>());
                var wire = invocation.ToWire();
                _ = wire.FromWire();
                var result = engine.RunAsync(prepared, invocation, new LocalHost(), budget, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                _ = OutcomeCodec.Encode(result);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed class LocalHost : IFunctionHost
    {
        public ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken) =>
            ValueTask.FromResult<HostCallResult>(new HostCallAnswer("{\"kind\":\"not_found\"}"u8.ToArray()));

        public void Log(FunctionLogLine line)
        {
        }

        public DateTimeOffset Now() => TimeProvider.System.GetUtcNow();

        public void Random(Span<byte> destination) => RandomNumberGenerator.Fill(destination);
    }
}
