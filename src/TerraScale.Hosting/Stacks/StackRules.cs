using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace TerraScale.Hosting;

public static partial class StackRules
{
    public static JsonSerializerOptions StrictJsonOptions { get; } = CreateStrictJsonOptions();

    public static bool ValidName(string? value) =>
        value is { Length: >= 1 and <= 32 } && char.IsAsciiLetterLower(value[0]) && value[^1] != '-'
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static bool ValidVersion(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    public static (StackSpec Spec, string Version) Prepare(StackSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var normalized = Canonical(spec);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, StrictJsonOptions);
        return (normalized, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static StackSpec Canonical(StackSpec spec) => spec with
    {
        Regions = [.. spec.Regions.Order(StringComparer.Ordinal)],
        Services = [.. spec.Services.OrderBy(s => s.Name, StringComparer.Ordinal).Select(service => service with
        {
            Environment = Sorted(service.Environment),
            Secrets = Sorted(service.Secrets),
            DependsOn = [.. (service.DependsOn ?? []).Order(StringComparer.Ordinal)],
            Volumes = [.. (service.Volumes ?? []).Order(StringComparer.Ordinal)],
            ReadyPath = service.Port is null ? null : service.ReadyPath ?? "/",
        })],
    };

    private static Dictionary<string, string> Sorted(IReadOnlyDictionary<string, string>? input) =>
        input is null ? [with(StringComparer.Ordinal)]
            : input.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);

    public static bool Persistent(StackSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Services.Any(static service => service.Volumes is { Count: > 0 });
    }

    public static string? Check(StackSpec? spec, bool requireDigest)
    {
        if (spec is null || !ValidName(spec.Name))
        {
            return "Choose a stack name of 1–32 lowercase letters, digits or hyphens, starting with a letter.";
        }

        if (spec.Regions is not { Count: >= 1 and <= 12 } || spec.Regions.Any(r => !ValidName(r) || r.Length > 16)
            || spec.Regions.Distinct(StringComparer.Ordinal).Count() != spec.Regions.Count)
        {
            return "Specify 1–12 distinct regions.";
        }

        if (spec.Replicas is < 1 or > 8 || spec.Services is not { Count: >= 1 and <= 8 }
            || spec.Services.Any(s => s is null || !ValidName(s.Name))
            || spec.Services.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() != spec.Services.Count)
        {
            return "Choose 1–8 replicas per region and 1–8 uniquely named services.";
        }

        if (spec.Services.Count(s => s.Port is not null) != 1)
        {
            return "Publish exactly one web service port. Other services are accessible by name on the private network.";
        }

        if (Persistent(spec) && (spec.Regions.Count != 1 || spec.Replicas != 1))
        {
            return "Named volumes require one replica in one region. Move shared state to a replicated service before scaling out.";
        }

        foreach (var service in spec.Services)
        {
            if (CheckService(service, requireDigest) is { } error)
            {
                return $"Service '{service.Name}': {error}";
            }
        }

        var ready = new HashSet<string>(StringComparer.Ordinal);
        for (var pass = 0; pass < spec.Services.Count; pass++)
        {
            foreach (var service in spec.Services.Where(service => service.DependsOn is null || service.DependsOn.All(ready.Contains)))
            {
                ready.Add(service.Name);
            }
        }

        return ready.Count == spec.Services.Count ? null : "Dependencies must name existing services without cycles.";
    }

    private static string? CheckService(StackService service, bool requireDigest)
    {
        if (service.Image is not { Length: >= 1 and <= 320 } || !ImagePattern().IsMatch(service.Image)
            || (requireDigest && !service.Image.Contains("@sha256:", StringComparison.Ordinal)))
        {
            return "Use an OCI image reference pinned by @sha256 digest for deployment.";
        }

        if (service.User is { } user && (user.Split(':') is not { Length: 1 or 2 } ids
            || ids.Any(id => id.Length is 0 or > 9 || !id.All(char.IsAsciiDigit) || id[0] == '0')))
        {
            return "Set user to a positive numeric UID or UID:GID.";
        }

        if (service.CpuMilli is < 50 or > 16000 || service.MemoryMiB is < 32 or > 65536)
        {
            return "Choose 50–16000 millicores and 32–65536 MiB of memory.";
        }

        if (service.Port is < 1 or > 65535 || (service.Port is null && service.ReadyPath is not null)
            || service.ReadyPath is { } path && (path.Length is < 1 or > 256 || path[0] != '/'
                || path.StartsWith("//", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal)
                || path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.' or '~'))))
        {
            return "Use a valid TCP port and a local HTTP readiness path.";
        }

        if (service.DependsOn is { } dependencies && (dependencies.Count > 7 || dependencies.Any(d => !ValidName(d))
            || dependencies.Distinct(StringComparer.Ordinal).Count() != dependencies.Count))
        {
            return "List each dependency once.";
        }

        if (service.Command is { } command && (command.Count is 0 or > 64 || command.Any(a => !ValidText(a))))
        {
            return "Supply a nonempty array of at most 64 command arguments.";
        }

        if (service.Environment is { } env && (env.Count > 64 || env.Any(p => !ValidKey(p.Key) || !ValidText(p.Value)))
            || service.Secrets is { } secrets && (secrets.Count > 32 || secrets.Any(p => !ValidKey(p.Key)
                || !ValidKey(p.Value) || service.Environment?.ContainsKey(p.Key) == true)))
        {
            return "Use distinct environment keys and secret references. TS_REGION and TS_STACK are set by the host.";
        }

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in service.Volumes ?? [])
        {
            if (mount is not { Length: > 0 and <= 256 } || mount.Split(':') is not [var volume, var target]
                || !ValidVolume(volume) || !target.StartsWith('/') || target.Split('/').Skip(1).Any(segment =>
                    segment is "" or "." or ".." || segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                || !targets.Add(target) || targets.Count > 8)
            {
                return "Use up to eight named volumes with unique absolute targets such as data:/data.";
            }

            if (target == "/tmp" || target.StartsWith("/tmp/", StringComparison.Ordinal))
            {
                return "Do not mount named volumes on /tmp or paths under /tmp; /tmp is reserved for the runtime tmpfs mount.";
            }
        }

        return null;
    }

    public static bool ValidVolume(string? name) => name is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool ValidKey(string? key) => key is { Length: >= 1 and <= 128 } and not ("TS_REGION" or "TS_STACK")
        && (char.IsAsciiLetter(key[0]) || key[0] == '_') && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool ValidText(string? value) => value is { Length: <= 4096 } && !value.Contains('\0');

    private static JsonSerializerOptions CreateStrictJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    [GeneratedRegex(@"\A(?:[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?/)?(?:[a-z0-9]+(?:[._-]+[a-z0-9]+)*/)*[a-z0-9]+(?:[._-]+[a-z0-9]+)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(?:@sha256:[a-f0-9]{64})?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ImagePattern();
}
