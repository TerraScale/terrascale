using System.Collections.Frozen;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsWords
{
    private const int MaxTerms = 6;

    private static readonly FrozenSet<string> Ignored = new[]
    {
        "a", "an", "and", "are", "can", "do", "does", "for", "from", "how", "i", "in", "is", "it", "me", "my", "of", "on", "or", "the", "to", "what", "when", "where", "which", "with", "you", "your",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[][] SameMeaning =
    [
        ["price", "pricing", "cost", "billing", "plan", "pay", "payment", "fee"],
        ["limit", "quota", "allowance", "maximum", "cap"],
        ["forgot", "forgotten", "reset", "lost", "recover", "recovery"],
        ["password", "passphrase", "credential"],
        ["delete", "remove", "drop", "erase", "destroy"],
        ["database", "db"],
        ["signin", "login", "logon"],
        ["signup", "register", "registration"],
        ["signout", "logout"],
        ["realtime", "live", "subscribe", "stream", "watch"],
        ["queue", "queues", "worker", "consumer", "producer", "dlq"],
        ["file", "storage", "bucket", "upload", "object"],
        ["schedule", "scheduled", "cron", "job", "timer"],
        ["backup", "restore", "snapshot"],
        ["team", "teammate", "member", "colleague"],
        ["invite", "invitation"],
        ["role", "permission", "access"],
        ["mfa", "2fa", "totp", "authenticator"],
        ["sso", "oauth", "oidc", "social"],
        ["region", "location", "datacenter"],
        ["search", "find", "lookup"],
        ["query", "filter", "querying"],
        ["embedding", "vector", "similarity", "semantic"],
        ["install", "setup", "quickstart", "start"],
        ["invoice", "receipt", "refund", "billing"],
        ["error", "failure", "exception"],
        ["speed", "fast", "latency", "performance"],
        ["relation", "reference", "foreign", "join"],
        ["csharp", "dotnet", "net"],
        ["javascript", "typescript", "js", "ts", "node"],
        ["golang", "go"],
        ["branch", "preview"],
        ["function", "app", "deploy"],
    ];

    private static readonly FrozenDictionary<string, string[]> Synonyms = SameMeaning
        .SelectMany(static group => group.Select(word => (Word: Stem(word), Others: group.Select(Stem).ToArray())))
        .GroupBy(static entry => entry.Word, StringComparer.Ordinal)
        .ToFrozenDictionary(
            static entries => entries.Key,
            static entries => entries.SelectMany(static entry => entry.Others).Where(other => other != entries.Key).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);

    public static string[] SynonymsOf(string stem) => Synonyms.GetValueOrDefault(stem) ?? [];

    public static IReadOnlyList<string> QueryTerms(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var joined = query.ToLowerInvariant()
            .Replace("sign in", "signin", StringComparison.Ordinal)
            .Replace("log in", "login", StringComparison.Ordinal)
            .Replace("sign up", "signup", StringComparison.Ordinal)
            .Replace("sign out", "signout", StringComparison.Ordinal)
            .Replace("log out", "logout", StringComparison.Ordinal)
            .Replace("real time", "realtime", StringComparison.Ordinal)
            .Replace("c#", "csharp", StringComparison.Ordinal)
            .Replace(".net", "dotnet", StringComparison.Ordinal);
        var all = new List<string>();
        foreach (var word in Split(joined))
        {
            var stem = Stem(word);
            if (!all.Contains(stem, StringComparer.Ordinal))
            {
                all.Add(stem);
            }
        }

        var meaningful = all.Where(static word => !Ignored.Contains(word)).ToList();
        return [.. (meaningful.Count > 0 ? meaningful : all).Take(MaxTerms)];
    }

    public static IEnumerable<string> Split(string text) => Ranges(text).Select(range => text[range].ToLowerInvariant());

    public static IEnumerable<Range> Ranges(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (inWord && start < 0)
            {
                start = i;
            }
            else if (!inWord && start >= 0)
            {
                yield return start..i;
                start = -1;
            }
        }
    }

    public static string Stem(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 4 && (word.EndsWith("xes", StringComparison.Ordinal) || word.EndsWith("ches", StringComparison.Ordinal) || word.EndsWith("shes", StringComparison.Ordinal) || word.EndsWith("sses", StringComparison.Ordinal)))
        {
            return word[..^2];
        }

        return word.Length > 3 && word[^1] == 's' && word[^2] != 's' ? word[..^1] : word;
    }

    public static bool IsNearMiss(string typed, string word)
    {
        ArgumentNullException.ThrowIfNull(typed);
        ArgumentNullException.ThrowIfNull(word);
        if (typed.Length < 4 || typed[0] != word[0] && typed.Length < 6)
        {
            return false;
        }

        var allowed = typed.Length >= 8 ? 2 : 1;
        return Math.Abs(typed.Length - word.Length) <= allowed && Distance(typed, word) <= allowed;
    }

    private static int Distance(string left, string right)
    {
        var beforePrevious = new int[right.Length + 1];
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var cost = left[row - 1] == right[column - 1] ? 0 : 1;
                var best = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1), previous[column - 1] + cost);
                if (row > 1 && column > 1 && left[row - 1] == right[column - 2] && left[row - 2] == right[column - 1])
                {
                    best = Math.Min(best, beforePrevious[column - 2] + 1);
                }

                current[column] = best;
            }

            (beforePrevious, previous, current) = (previous, current, beforePrevious);
        }

        return previous[right.Length];
    }
}
