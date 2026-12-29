using System.Runtime.CompilerServices;

namespace TerraScale.Hosting;

public sealed class AppSecretRedaction
{
    private static readonly ConditionalWeakTable<AppInvocation, AppSecretRedaction> Active = new();
    private readonly List<string> values = [];
    private int characters;
    private bool suppress;

    internal void Attach(AppInvocation invocation) => Active.AddOrUpdate(invocation, this);

    internal static void Detach(AppInvocation invocation) => Active.Remove(invocation);

    public static void Remember(AppInvocation invocation, string value)
    {
        if (value.Length < 8)
        {
            return;
        }

        var state = Active.GetOrCreateValue(invocation);
        if (state.suppress || state.values.Contains(value))
        {
            return;
        }

        if (state.values.Count >= 128 || value.Length > 262144 - state.characters)
        {
            state.suppress = true;
            state.values.Clear();
            return;
        }

        state.characters += value.Length;
        state.values.Add(value);
        state.values.Sort(static (left, right) => right.Length.CompareTo(left.Length));
    }

    public static string Clean(AppInvocation invocation, string text)
    {
        if (!Active.TryGetValue(invocation, out var state))
        {
            return text;
        }

        if (state.suppress)
        {
            return AppLogScrubber.Redacted;
        }

        foreach (var secret in state.values)
        {
            text = text.Replace(secret, AppLogScrubber.Redacted, StringComparison.Ordinal);
        }

        return text;
    }
}
