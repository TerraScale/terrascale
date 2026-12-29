using System.Buffers;

namespace TerraScale.Hosting;

public sealed class AppOrigins(string domain, int localPort)
{
    private const int ProjectIdLength = 26;
    private static readonly SearchValues<char> LabelChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");
    private static readonly SearchValues<char> ProjectIdChars = SearchValues.Create("0123456789abcdefghjkmnpqrstvwxyz");
    private static readonly SearchValues<char> VersionChars = SearchValues.Create("0123456789abcdef");
    private readonly string _domain = Normalize(domain);

    public bool Enabled => _domain.Length != 0;

    public bool Owns(string host) =>
        !string.IsNullOrEmpty(host) && OwnsSpan(host.AsSpan());

    public bool OwnsSpan(ReadOnlySpan<char> host)
    {
        if (!Enabled || host.IsEmpty || host.Contains(':'))
        {
            return false;
        }

        if (host[^1] == '.')
        {
            host = host[..^1];
        }

        return host.Equals(_domain, StringComparison.OrdinalIgnoreCase)
            || (host.Length > _domain.Length + 1
                && host[^(_domain.Length + 1)] == '.'
                && host.EndsWith(_domain, StringComparison.OrdinalIgnoreCase));
    }

    public AppKey? Resolve(string host)
    {
        var normalized = Normalize(host);
        if (!Enabled || !IsSubdomain(normalized))
        {
            return null;
        }

        var label = normalized.AsSpan(0, normalized.Length - _domain.Length - 1);
        var separator = label.Length - ProjectIdLength - 1;
        if (separator is < 1 or > 32 || label[separator] != '-')
        {
            return null;
        }

        var projectId = label[^ProjectIdLength..];
        if (projectId[0] is < '0' or > '7' || projectId.ContainsAnyExcept(ProjectIdChars))
        {
            return null;
        }

        var name = label[..separator].ToString();
        return IsValidName(name) ? new AppKey(projectId.ToString().ToUpperInvariant(), name) : null;
    }

    public string Url(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Enabled)
        {
            return string.Empty;
        }

        var host = $"{key.Name}-{key.ProjectId.ToLowerInvariant()}.{_domain}";
        return _domain == "localhost" ? $"http://{host}:{localPort}" : $"https://{host}";
    }

    public static bool IsValidProjectId(string? value) =>
        value is { Length: ProjectIdLength } && value[0] is >= '0' and <= '7'
        && !value.ToLowerInvariant().AsSpan().ContainsAnyExcept(ProjectIdChars);

    public static bool IsValidName(string? value) =>
        value is { Length: >= 1 and <= 32 } && char.IsAsciiLetterLower(value[0]) && value[^1] != '-'
        && !value.AsSpan().ContainsAnyExcept(LabelChars);

    public static bool IsReservedName(string? value) => value is "metrics" or "registry" or "suspensions";

    public static bool IsValidVersion(string? value) =>
        value is { Length: 64 } && !value.AsSpan().ContainsAnyExcept(VersionChars);

    public static bool IsValidDomain(string? value)
    {
        if (value is null)
        {
            return false;
        }

        var host = Normalize(value);
        if (host == "localhost")
        {
            return true;
        }

        if (host.Length is < 3 or > 253 || !host.Contains('.'))
        {
            return false;
        }

        var labels = host.Split('.');
        return labels[^1].Any(char.IsAsciiLetter)
            && labels.All(static label => label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-'
                && !label.AsSpan().ContainsAnyExcept(LabelChars));
    }

    private bool IsSubdomain(string host) =>
        host.Length > _domain.Length + 1
        && host[^(_domain.Length + 1)] == '.'
        && host.EndsWith(_domain, StringComparison.Ordinal);

    private static string Normalize(string host) => (host.EndsWith('.') ? host[..^1] : host).ToLowerInvariant();
}
