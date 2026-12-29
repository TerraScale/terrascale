using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal static class AppAnalyticsFunnels
{
    public const string StepPage = "page";
    public const string StepEvent = "event";
    public const int MaxHitsPerVisitor = 64;

    public static bool TryParseSteps(string? raw, out IReadOnlyList<AppAnalyticsFunnelStepInput> steps, out AppAnalyticsInvalidFunnel? error)
    {
        steps = [];
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = new AppAnalyticsInvalidFunnel("invalid_funnel", "steps query parameter is required.");
            return false;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > AppAnalyticsConfig.MaxFunnelSteps)
        {
            error = new AppAnalyticsInvalidFunnel(
                "invalid_funnel",
                $"steps must contain between 1 and {AppAnalyticsConfig.MaxFunnelSteps} entries.");
            return false;
        }

        var parsed = new List<AppAnalyticsFunnelStepInput>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon == part.Length - 1)
            {
                error = new AppAnalyticsInvalidFunnel("invalid_funnel", "Each step must use page:/path or event:name format.");
                return false;
            }

            var kind = part[..colon].ToLowerInvariant();
            var targetRaw = part[(colon + 1)..];
            if (kind == StepPage)
            {
                parsed.Add(new AppAnalyticsFunnelStepInput(StepPage, AppAnalyticsPrivacy.NormalizePath(targetRaw)));
            }
            else if (kind == StepEvent)
            {
                if (!AppAnalyticsPrivacy.IsValidEventName(targetRaw))
                {
                    error = new AppAnalyticsInvalidFunnel("invalid_funnel", "Invalid event name in funnel step.");
                    return false;
                }

                parsed.Add(new AppAnalyticsFunnelStepInput(StepEvent, targetRaw));
            }
            else
            {
                error = new AppAnalyticsInvalidFunnel("invalid_funnel", "Funnel step kind must be page or event.");
                return false;
            }
        }

        steps = parsed;
        return true;
    }

    public static string EncodeSteps(IReadOnlyList<AppAnalyticsFunnelStepInput> steps)
    {
        var parts = new string[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            parts[i] = $"{steps[i].Kind}:{steps[i].Target}";
        }

        return string.Join(',', parts);
    }

    public static IReadOnlyList<AppAnalyticsFunnelVisitorMatch> ExtractVisitorMatches(
        IReadOnlyDictionary<ulong, List<(long TimestampMs, string StepKey)>> visitorSteps,
        IReadOnlyList<AppAnalyticsFunnelStepInput> steps)
    {
        var stepKeys = BuildStepKeys(steps);
        var matches = new List<AppAnalyticsFunnelVisitorMatch>();
        foreach (var (visitorHash, sequence) in visitorSteps)
        {
            if (sequence.Count == 0)
            {
                continue;
            }

            List<AppAnalyticsFunnelHit>? hits = null;
            for (var i = 0; i < sequence.Count; i++)
            {
                var (ts, key) = sequence[i];
                for (var s = 0; s < stepKeys.Length; s++)
                {
                    if (!string.Equals(key, stepKeys[s], StringComparison.Ordinal))
                    {
                        continue;
                    }

                    hits ??= [];
                    if (hits.Count < MaxHitsPerVisitor)
                    {
                        hits.Add(new AppAnalyticsFunnelHit(ts, (byte)s));
                    }
                }
            }

            if (hits is not null && hits.Count > 0)
            {
                matches.Add(new AppAnalyticsFunnelVisitorMatch(visitorHash, hits));
            }
        }

        return matches;
    }

    public static AppAnalyticsFunnelResponse MergeAndEvaluate(
        AppKey key,
        string day,
        IReadOnlyList<AppAnalyticsFunnelStepInput> steps,
        IReadOnlyList<AppAnalyticsFunnelPartialResponse> partials,
        AppAnalyticsCoverage coverage)
    {
        var stepCount = steps.Count;
        var merged = new Dictionary<ulong, List<AppAnalyticsFunnelHit>>();

        for (var p = 0; p < partials.Count; p++)
        {
            var matches = partials[p].Matches;
            for (var m = 0; m < matches.Count; m++)
            {
                var match = matches[m];
                if (match.Hits.Count == 0)
                {
                    continue;
                }

                if (!merged.TryGetValue(match.VisitorHash, out var list))
                {
                    list = new List<AppAnalyticsFunnelHit>(match.Hits.Count);
                    merged[match.VisitorHash] = list;
                }

                for (var i = 0; i < match.Hits.Count; i++)
                {
                    var hit = match.Hits[i];
                    if (hit.StepIndex < stepCount && list.Count < MaxHitsPerVisitor * 2)
                    {
                        list.Add(hit);
                    }
                }
            }
        }

        var counts = new long[stepCount];
        foreach (var list in merged.Values)
        {
            list.Sort(static (a, b) =>
            {
                var cmp = a.TimestampMs.CompareTo(b.TimestampMs);
                return cmp != 0 ? cmp : a.StepIndex.CompareTo(b.StepIndex);
            });

            var nextStep = 0;
            for (var i = 0; i < list.Count && nextStep < stepCount; i++)
            {
                var stepIdx = list[i].StepIndex;
                if (stepIdx == nextStep)
                {
                    counts[nextStep]++;
                    nextStep++;
                }
            }
        }

        var results = new List<AppAnalyticsFunnelStepResult>(stepCount);
        var startCount = stepCount > 0 ? counts[0] : 0;
        for (var s = 0; s < stepCount; s++)
        {
            var prevCount = s == 0 ? counts[0] : counts[s - 1];
            var convPrev = prevCount > 0 ? Math.Round((double)counts[s] / prevCount, 4) : 0.0;
            var convStart = startCount > 0 ? Math.Round((double)counts[s] / startCount, 4) : 0.0;
            results.Add(new AppAnalyticsFunnelStepResult(
                s,
                steps[s].Kind,
                steps[s].Target,
                counts[s],
                convPrev,
                convStart));
        }

        return new AppAnalyticsFunnelResponse(
            key.ProjectId,
            key.Name,
            day,
            AppAnalyticsConfig.VisitorNoteText,
            results,
            coverage);
    }

    public static string StepKey(string kind, string target) => $"{kind}:{target}";

    private static string[] BuildStepKeys(IReadOnlyList<AppAnalyticsFunnelStepInput> steps)
    {
        var keys = new string[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            keys[i] = StepKey(steps[i].Kind, steps[i].Target);
        }

        return keys;
    }
}
