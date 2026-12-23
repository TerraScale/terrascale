using System.Collections.Frozen;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Projects;

namespace TerraScale.Server.Features.Analytics;

public sealed record EndpointName(string Key, string Method, string Route, string Name, string Area, string Group);

public readonly record struct NamedRoute(EndpointName Endpoint);

public readonly record struct UnknownAddress(string Group);

public readonly record struct UnsupportedMethod(string Group);

public readonly record struct NotRecorded(string Group);

public readonly record struct RetiredRoute(string Key, string Group);

public readonly record struct SummarizedArea(string? Group);

public readonly union StoredEndpoint(NamedRoute, UnknownAddress, UnsupportedMethod, NotRecorded, RetiredRoute, SummarizedArea);

public sealed class EndpointNames
{
    public const char RoutePrefix = '@';

    public const char UnknownPrefix = '?';

    public const char MethodPrefix = '!';

    public const char GroupSeparator = '.';

    public const char SummaryPrefix = '~';

    public const string WholeProject = "*";

    private const string ProjectPrefix = "/projects/{projectId}";

    private static readonly string[] EveryMethod = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    private FrozenDictionary<string, EndpointName[]> _byPattern = FrozenDictionary<string, EndpointName[]>.Empty;
    private FrozenDictionary<string, EndpointName> _byKey = FrozenDictionary<string, EndpointName>.Empty;
    private FrozenDictionary<string, string> _unknownKeys = FrozenDictionary<string, string>.Empty;
    private FrozenDictionary<string, string> _methodKeys = FrozenDictionary<string, string>.Empty;
    private bool _loaded;

    public IReadOnlyCollection<EndpointName> All => _byKey.Values;

    public IReadOnlyList<string> Load(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var byPattern = new Dictionary<string, List<EndpointName>>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, EndpointName>(StringComparer.Ordinal);
        var unnamed = new List<string>();
        var clashes = new List<string>();
        foreach (var endpoint in sources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>())
        {
            if (endpoint.RoutePattern.RawText is not { } route || ProjectAccessPolicy.Relative(route) is not { } relative)
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } declared ? declared : EveryMethod;
            var summary = endpoint.Metadata.GetMetadata<IEndpointSummaryMetadata>()?.Summary?.Trim();
            if (string.IsNullOrEmpty(summary))
            {
                unnamed.Add($"{string.Join(',', methods)} {route} ({endpoint.DisplayName ?? "unnamed endpoint"})");
            }

            var canonical = ProjectPrefix + relative;
            var area = endpoint.Metadata.GetMetadata<ITagsMetadata>()?.Tags is [{ Length: > 0 } tag, ..] ? char.ToUpperInvariant(tag[0]) + tag[1..] : string.Empty;
            var group = GroupOf(relative);
            if (!byPattern.TryGetValue(route, out var names))
            {
                byPattern[route] = names = [];
            }

            for (var i = 0; i < methods.Count; i++)
            {
                var method = methods[i].ToUpperInvariant();
                var name = new EndpointName(KeyOf(group, method, relative), method, canonical, string.IsNullOrEmpty(summary) ? $"{method} {relative}" : summary, area, group);
                if (byKey.TryGetValue(name.Key, out var existing) && (existing.Method != method || existing.Route != canonical))
                {
                    clashes.Add($"{method} {canonical} and {existing.Method} {existing.Route}");
                }

                byKey[name.Key] = byKey.TryGetValue(name.Key, out var first) ? first : name;
                names.Add(byKey[name.Key]);
            }
        }

        var problems = new List<string>(2);
        if (unnamed.Count > 0)
        {
            problems.Add($"Every project route needs a plain name, which the console shows in Top endpoints. Add Summary(\"...\") next to: {string.Join(", ", unnamed)}.");
        }

        if (clashes.Count > 0)
        {
            problems.Add($"These routes share a stored key, so rename one of them: {string.Join(", ", clashes)}.");
        }

        var groups = EndpointGroups.All;
        _unknownKeys = groups.ToFrozenDictionary(static group => group, static group => UnknownPrefix + group, StringComparer.Ordinal);
        _methodKeys = groups.ToFrozenDictionary(static group => group, static group => MethodPrefix + group, StringComparer.Ordinal);
        _byPattern = byPattern.ToFrozenDictionary(static pair => pair.Key, static pair => pair.Value.ToArray(), StringComparer.Ordinal);
        _byKey = byKey.ToFrozenDictionary(StringComparer.Ordinal);
        Volatile.Write(ref _loaded, true);
        return problems;
    }

    public string? KeyFor(Endpoint? endpoint, string method)
    {
        if (endpoint is not RouteEndpoint { RoutePattern.RawText: { } pattern } || !_byPattern.TryGetValue(pattern, out var names))
        {
            return null;
        }

        foreach (var name in names)
        {
            if (string.Equals(name.Method, method, StringComparison.OrdinalIgnoreCase))
            {
                return name.Key;
            }
        }

        return null;
    }

    public string UnmatchedKey(string group, int status)
    {
        if (!Volatile.Read(ref _loaded))
        {
            return group;
        }

        var keys = status == StatusCodes.Status405MethodNotAllowed ? _methodKeys : _unknownKeys;
        return keys.TryGetValue(group, out var key)
            ? key
            : (status == StatusCodes.Status405MethodNotAllowed ? MethodPrefix : UnknownPrefix) + group;
    }

    public StoredEndpoint Resolve(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
        {
            return new NotRecorded(EndpointGroups.Other);
        }

        if (key[0] == RoutePrefix)
        {
            return _byKey.TryGetValue(key, out var name) ? new NamedRoute(name) : new RetiredRoute(key, GroupInKey(key));
        }

        if (key[0] == UnknownPrefix)
        {
            return new UnknownAddress(key[1..]);
        }

        if (key[0] == SummaryPrefix)
        {
            return new SummarizedArea(key.Length > 1 ? key[1..] : null);
        }

        return key[0] == MethodPrefix ? new UnsupportedMethod(key[1..]) : new NotRecorded(key);
    }

    public static bool IsLegacy(string key) =>
        key.Length == 0 || key[0] is not (RoutePrefix or UnknownPrefix or MethodPrefix or SummaryPrefix);

    public static string KeyOf(string group, string method, string relative)
    {
        ArgumentNullException.ThrowIfNull(group);
        var hash = 2166136261u;
        foreach (var c in method)
        {
            hash = (hash ^ c) * 16777619u;
        }

        hash = (hash ^ ' ') * 16777619u;
        foreach (var c in relative)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return string.Create(group.Length + 10, (group, hash), static (span, state) =>
        {
            span[0] = RoutePrefix;
            state.group.AsSpan().CopyTo(span[1..]);
            span[state.group.Length + 1] = GroupSeparator;
            state.hash.TryFormat(span[(state.group.Length + 2)..], out _, "x8", System.Globalization.CultureInfo.InvariantCulture);
        });
    }

    public static string GroupInKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var separator = key.IndexOf(GroupSeparator, StringComparison.Ordinal);
        return key.Length > 0 && key[0] == RoutePrefix && separator > 1 ? key[1..separator] : EndpointGroups.Other;
    }

    private static string GroupOf(string relative)
    {
        var path = relative.AsSpan().TrimStart('/');
        Span<Range> ranges = stackalloc Range[16];
        var count = path.Split(ranges, '/', StringSplitOptions.RemoveEmptyEntries);
        return EndpointGroups.ClassifySection(path, ranges[..count]);
    }
}

public static partial class EndpointNameCheck
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddEndpointNames()
        {
            services.TryAddSingleton<EndpointNames>();
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication RequireEndpointNames()
        {
            var problems = app.Services.GetRequiredService<EndpointNames>().Load(((IEndpointRouteBuilder)app).DataSources);
            if (problems.Count == 0)
            {
                return app;
            }

            var message = string.Join(" ", problems);
            if (app.Services.GetRequiredService<ServerConfig>().IsLocalDev)
            {
                throw new InvalidOperationException(message);
            }

            LogUnnamedRoutes(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TerraScale.Startup"), message);
            return app;
        }
    }

    [LoggerMessage(EventId = 7649, Level = LogLevel.Warning, Message = "Top endpoints shows the method and route in place of a missing name: {Problems}")]
    private static partial void LogUnnamedRoutes(ILogger logger, string problems);
}
