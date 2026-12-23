using System.Text.RegularExpressions;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public static partial class FunctionNames
{
    public const string Production = "production";

    public static bool IsFunction(string? name) => name is not null && FunctionPattern().IsMatch(name);

    public static bool IsHandler(string? name) => name is not null && HandlerPattern().IsMatch(name);

    public static bool IsEnvironment(string? name) => name is not null && EnvironmentPattern().IsMatch(name);

    public static bool IsSecret(string? name) => name is not null && SecretPattern().IsMatch(name);

    public static bool IsDatabase(string? name) => name is { Length: >= 1 and <= 63 } && DatabasePattern().IsMatch(name);

    public static FunctionLanguage? Language(string? name) => name switch
    {
        "javascript" => FunctionLanguage.JavaScript,
        "csharp" => FunctionLanguage.CSharp,
        _ => null,
    };

    public static string Language(FunctionLanguage language) => language switch
    {
        FunctionLanguage.JavaScript => "javascript",
        FunctionLanguage.CSharp => "csharp",
        _ => throw new ArgumentOutOfRangeException(nameof(language)),
    };

    [GeneratedRegex("^[a-z][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionPattern();

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex HandlerPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentPattern();

    [GeneratedRegex("^[A-Z_][A-Z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex DatabasePattern();
}
