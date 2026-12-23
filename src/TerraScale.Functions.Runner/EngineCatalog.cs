using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

internal static class EngineCatalog
{
    public static ReadOnlyMemory<byte> WarmArtifact(FunctionLanguage language) => language switch
    {
        FunctionLanguage.JavaScript => "export default async (ctx, event) => ({ ok: true, size: JSON.stringify(event).length });"u8.ToArray(),
        FunctionLanguage.CSharp => ReadOnlyMemory<byte>.Empty,
        _ => throw new ArgumentOutOfRangeException(nameof(language)),
    };

    public static IFunctionEngine? Create(FunctionLanguage language, bool roundTrip)
    {
        if (roundTrip)
        {
            return new RoundTripEngine(language);
        }

        return language switch
        {
            FunctionLanguage.JavaScript => new JavaScript.JintFunctionEngine(),
            FunctionLanguage.CSharp => null,
            _ => throw new ArgumentOutOfRangeException(nameof(language)),
        };
    }
}
