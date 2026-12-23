using System.Globalization;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.JavaScript;

internal enum ThrownKind
{
    Plain,
    User,
    Host,
}

internal sealed record Thrown(ThrownKind Kind, string Name, string Message, string Code, int Status, string Capability, IReadOnlyList<FunctionStackFrame> Stack);

internal static partial class ErrorMapper
{
    public const int MaxMessageChars = 4096;
    private const int MaxFrames = 32;

    [GeneratedRegex(@"^\s*at (?:(?<fn>[^\s(][^(]*?) \()?(?<file>[^()]+?):(?<line>\d+):(?<col>\d+)\)?\s*$", RegexOptions.Multiline)]
    private static partial Regex FramePattern();

    public static Thrown FromValue(JsValue thrown, ThrownKind kind, LoadedModule module, string? fallbackStack)
    {
        if (thrown is not ObjectInstance error)
        {
            return new Thrown(ThrownKind.Plain, "Error", Clip("Uncaught " + Describe(thrown)), string.Empty, 0, string.Empty, Frames(fallbackStack, module));
        }

        var name = Text(error, "name") ?? "Error";
        var message = Text(error, "message") ?? Describe(thrown);
        var stack = Frames(Text(error, "stack") ?? fallbackStack, module);
        if (stack.Count == 0)
        {
            stack = Frames(fallbackStack, module);
        }

        return new Thrown(kind, Clip(name), Clip(message), Clip(Text(error, "code") ?? string.Empty), Status(error), Clip(Text(error, "capability") ?? string.Empty), stack);
    }

    public static FunctionSourceLocation? CallerLocation(string stack, LoadedModule module) =>
        Frames(stack, module).FirstOrDefault(static frame => frame.IsUserCode)?.Location;

    public static FunctionSourceLocation? TopUserLocation(IReadOnlyList<FunctionStackFrame> stack) =>
        stack.FirstOrDefault(static frame => frame.IsUserCode)?.Location;

    public static IReadOnlyList<FunctionStackFrame> Frames(string? stack, LoadedModule module)
    {
        if (string.IsNullOrEmpty(stack))
        {
            return [];
        }

        var frames = new List<FunctionStackFrame>();
        foreach (Match match in FramePattern().Matches(stack))
        {
            if (frames.Count >= MaxFrames)
            {
                break;
            }

            var file = match.Groups["file"].Value.Trim();
            if (!int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var line)
                || !int.TryParse(match.Groups["col"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var column))
            {
                continue;
            }

            var function = match.Groups["fn"].Success ? match.Groups["fn"].Value.Trim() : null;
            if (function is "delegate")
            {
                continue;
            }

            var location = SourceMap.Locate(module.Map, file, line, column, module.File);
            if (function is null && string.Equals(file, module.File, StringComparison.Ordinal) && module.Map?.Map(line, column - 1) is { Name: { } original })
            {
                function = original;
            }

            var user = string.Equals(file, module.File, StringComparison.Ordinal) && SourceMap.IsUserFile(location.File);
            frames.Add(new FunctionStackFrame(function, location, user));
        }

        return frames;
    }

    public static string Clip(string text) => text.Length <= MaxMessageChars ? text : text[..MaxMessageChars] + "…";

    private static int Status(ObjectInstance error)
    {
        try
        {
            var status = error.Get("status");
            var number = status.IsNumber() ? TypeConverter.ToNumber(status) : double.NaN;
            return double.IsFinite(number) ? (int)Math.Clamp(number, 0, 999) : 0;
        }
        catch (JavaScriptException)
        {
            return 0;
        }
    }

    private static string Describe(JsValue value)
    {
        try
        {
            return TypeConverter.ToString(value);
        }
        catch (JavaScriptException)
        {
            return "a value that cannot be shown";
        }
    }

    private static string? Text(ObjectInstance error, string property)
    {
        try
        {
            return error.Get(property) is JsString text ? text.ToString() : null;
        }
        catch (JavaScriptException)
        {
            return null;
        }
    }
}
