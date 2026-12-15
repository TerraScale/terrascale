using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record AllowedContainer(string ProjectId, string Service, string Repository, string Region, IReadOnlyList<string>? Digests = null)
{
    internal bool Permits(string digest) => Digests is not { } digests || digests.Contains(digest, StringComparer.Ordinal);
}

internal sealed record AllowedContainers(FrozenDictionary<string, IReadOnlyList<AllowedContainer>> ByProject)
{
    internal static readonly AllowedContainers Empty = new(FrozenDictionary<string, IReadOnlyList<AllowedContainer>>.Empty);

    internal IReadOnlyList<AllowedContainer> For(string projectId) =>
        ByProject.TryGetValue(projectId, out var services) ? services : [];

    internal AllowedContainer? Find(string projectId, string service) =>
        For(projectId).FirstOrDefault(entry => entry.Service == service);
}

internal readonly union AllowlistOutcome(AllowedContainers, ContainerError);

internal sealed partial class ContainerAllowlist(string file)
{
    internal const int MaxEntries = 256;
    internal const int MaxServicesPerProject = 8;
    internal const int MaxFileBytes = 256 * 1024;
    internal const int MaxDigestsPerService = 32;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
    };

    private static readonly FrozenSet<string> ReservedServices = FrozenSet.Create(StringComparer.Ordinal, "usage");

    private readonly Lock _gate = new();
    private DateTime _modified = DateTime.MinValue;
    private long _length = -1;
    private AllowlistOutcome _current = ContainerError.Unavailable("The container allowlist has not been read.");

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Entry(string ProjectId, string Service, string Repository, string Region, JsonElement Digests);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Document(IReadOnlyList<Entry> Services);

    internal AllowlistOutcome Current()
    {
        lock (_gate)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(file);
                info.Refresh();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return _current = ContainerError.Unavailable("The container allowlist cannot be read.");
            }

            if (!info.Exists)
            {
                _modified = DateTime.MinValue;
                _length = -1;
                return _current = ContainerError.Unavailable("The container allowlist cannot be read.");
            }

            if (info.LastWriteTimeUtc == _modified && info.Length == _length)
            {
                return _current;
            }

            _modified = info.LastWriteTimeUtc;
            _length = info.Length;
            return _current = info.Length > MaxFileBytes
                ? ContainerError.Unavailable("The container allowlist is too large.")
                : Parse(Read(info.FullName));
        }
    }

    internal static bool IsServiceName(string value) =>
        ServicePattern().IsMatch(value) && !ReservedServices.Contains(value);

    internal static bool IsRepository(string value)
    {
        if (value.Length > 200 || !RepositoryPattern().IsMatch(value))
        {
            return false;
        }

        var host = value[..value.IndexOf('/')];
        return host == "localhost" || host.Contains('.') || host.Contains(':');
    }

    private static byte[]? Read(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static AllowlistOutcome Parse(byte[]? bytes)
    {
        if (bytes is null)
        {
            return ContainerError.Unavailable("The container allowlist cannot be read.");
        }

        Document? document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(bytes, Options);
        }
        catch (JsonException)
        {
            return Misconfigured("is not valid JSON in the expected shape");
        }

        if (document?.Services is not { } entries)
        {
            return Misconfigured("must contain a services array");
        }

        if (entries.Count > MaxEntries)
        {
            return Misconfigured($"lists more than {MaxEntries} services");
        }

        var seen = new HashSet<(string, string)>();
        var byProject = new Dictionary<string, List<AllowedContainer>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || entry.ProjectId is not { Length: > 0 and <= 64 } projectId
                || !ProjectPattern().IsMatch(projectId)
                || entry.Service is not { } service || !IsServiceName(service)
                || entry.Repository is not { } repository || !IsRepository(repository)
                || entry.Region is not { Length: > 0 and <= 64 } region || !RegionPattern().IsMatch(region))
            {
                return Misconfigured("has an entry with an invalid projectId, service, repository or region");
            }

            if (Digests(entry.Digests) is not { } digests)
            {
                return Misconfigured($"has an entry whose digests is not an array of 1 to {MaxDigestsPerService} unique sha256 digests");
            }

            if (!seen.Add((projectId, service)))
            {
                return Misconfigured("lists the same project service twice");
            }

            if (!byProject.TryGetValue(projectId, out var list))
            {
                byProject[projectId] = list = [];
            }

            if (list.Count == MaxServicesPerProject)
            {
                return Misconfigured($"lists more than {MaxServicesPerProject} services for one project");
            }

            list.Add(new AllowedContainer(projectId, service, repository, region, digests.Length == 0 ? null : digests));
        }

        return new AllowedContainers(byProject.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => (IReadOnlyList<AllowedContainer>)[.. pair.Value.OrderBy(static entry => entry.Service, StringComparer.Ordinal)],
            StringComparer.Ordinal));
    }

    private static string[]? Digests(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() is 0 or > MaxDigestsPerService)
        {
            return null;
        }

        var digests = new List<string>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } digest
                || !ManifestDigestPattern().IsMatch(digest) || digests.Contains(digest, StringComparer.Ordinal))
            {
                return null;
            }

            digests.Add(digest);
        }

        return [.. digests];
    }

    private static ContainerError Misconfigured(string reason) =>
        ContainerError.Unavailable($"The container allowlist {reason}.");

    [GeneratedRegex("^[a-z](?:[a-z0-9-]{0,30}[a-z0-9])?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ServicePattern();

    [GeneratedRegex("^sha256:[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestDigestPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]+\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9_-]*[A-Za-z0-9])?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPattern();

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?(?::[0-9]{1,5})?(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)+\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();
}
