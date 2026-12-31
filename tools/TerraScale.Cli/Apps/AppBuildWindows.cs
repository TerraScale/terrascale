using System.Text.RegularExpressions;

namespace TerraScale.Cli.Apps;

internal static partial class AppBuildWindows
{
    [GeneratedRegex(@"\G([A-Z_][A-Z0-9_]*)=([^\s""']*)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\Acp ([\w./-]+) ([\w./-]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Copy();

    [GeneratedRegex(@"\Amkdir -p ([\w./-]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex MakeDirectory();

    internal static string Translate(string directory, string command, IDictionary<string, string?> environment)
    {
        var steps = new List<string>();
        foreach (var part in command.Split(" && ", StringSplitOptions.TrimEntries))
        {
            if (MakeDirectory().Match(part) is { Success: true } folder)
            {
                Directory.CreateDirectory(Path.Combine(directory, folder.Groups[1].Value));
                continue;
            }
            if (Copy().Match(part) is { Success: true } copy)
            {
                steps.Add($"copy /y \"{copy.Groups[1].Value.Replace('/', '\\')}\" \"{copy.Groups[2].Value.Replace('/', '\\')}\"");
                continue;
            }
            var step = part;
            while (Assignment().Match(step) is { Success: true } assignment)
            {
                environment[assignment.Groups[1].Value] = assignment.Groups[2].Value;
                step = step[assignment.Length..];
            }
            steps.Add(step);
        }

        return string.Join(" && ", steps);
    }
}
