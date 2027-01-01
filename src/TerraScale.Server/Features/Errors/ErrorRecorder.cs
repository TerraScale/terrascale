using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Errors;

public sealed class ErrorRecorder
{
    public const int MaxGroups = 200;
    public const int MaxRequestGroups = 150;
    public const int MaxProjectGroups = 50;
    public const string ServiceName = "terrascale";

    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<GroupKey, Page> _index = [];
    private readonly Queue<Page> _pages = [];
    private Page? _current;
    private long _sequence;

    private sealed class Page(string id)
    {
        public string Id { get; } = id;
        public Dictionary<GroupKey, ErrorGroup> Groups { get; } = [];
        public Dictionary<string, int> Projects { get; } = [with(StringComparer.Ordinal)];
        public int Requests { get; set; }
        public long UpdatedAt { get; set; }
        public int Reports { get; set; }

        public bool HasRoom(string? projectId) =>
            Groups.Count < MaxGroups && (projectId is null || (Requests < MaxRequestGroups && Projects.GetValueOrDefault(projectId) < MaxProjectGroups));
    }

    public ErrorRecorder(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public string BootId { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public void RecordRequest(string projectId, string method, string route, int statusCode, string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(code);
        method = KnownMethod(method);
        var key = GroupKey.ForRequest(projectId, method, route, statusCode, code);
        Record(key, RequestLevel(method, statusCode), null);
    }

    public void RecordLog(ErrorLevel level, string category, int eventId, string title, string? exceptionType, string? culprit, string? subject = null)
    {
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(title);
        if (subject is null && level is not (ErrorLevel.Warning or ErrorLevel.Error or ErrorLevel.Critical))
        {
            return;
        }

        var key = GroupKey.ForLog(category, eventId, eventId == 0 ? title : null, exceptionType, culprit, subject);
        Record(key, level, title);
    }

    public ErrorReport CreateReport(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        lock (_gate)
        {
            var now = Now();
            if (!_pages.TryDequeue(out var page))
            {
                return new ErrorReport(ServiceName, BootId, version, now, 0, []);
            }

            var groups = page.Groups.Values.ToList();
            groups.Sort(static (left, right) =>
            {
                var byTime = left.FirstAt.CompareTo(right.FirstAt);
                return byTime != 0 ? byTime : string.CompareOrdinal(left.Fingerprint, right.Fingerprint);
            });
            if (++page.Reports >= 3 && now - page.UpdatedAt >= 600_000)
            {
                foreach (var key in page.Groups.Keys)
                {
                    _index.Remove(key);
                }

                if (_current == page)
                {
                    _current = null;
                }
            }
            else
            {
                _pages.Enqueue(page);
            }

            return new ErrorReport(ServiceName, page.Id, version, now, 0, groups);
        }
    }

    public static ErrorLevel RequestLevel(string method, int statusCode) => statusCode switch
    {
        >= 500 => ErrorLevel.Error,
        404 when HttpMethods.IsGet(method) || HttpMethods.IsHead(method) => ErrorLevel.Info,
        _ => ErrorLevel.Warning,
    };

    private static string KnownMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
            || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method) || HttpMethods.IsOptions(method)
            ? HttpMethods.GetCanonicalizedValue(method)
            : "OTHER";

    private long Now() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private void Record(GroupKey key, ErrorLevel level, string? title)
    {
        lock (_gate)
        {
            var now = Now();
            if (_index.TryGetValue(key, out var page))
            {
                var previous = page.Groups[key];
                page.Groups[key] = previous with
                {
                    Count = previous.Count + 1,
                    LastAt = Math.Max(previous.LastAt, now),
                    Level = level > previous.Level ? level : previous.Level,
                };
            }
            else
            {
                if (_current is null || !_current.HasRoom(key.ProjectId))
                {
                    var id = _sequence == 0 ? BootId : string.Create(CultureInfo.InvariantCulture, $"{BootId}.{_sequence}");
                    _sequence++;
                    _current = new Page(id);
                    _pages.Enqueue(_current);
                }

                page = _current;
                if (key.ProjectId is { } owner)
                {
                    page.Requests++;
                    page.Projects[owner] = page.Projects.GetValueOrDefault(owner) + 1;
                }

                page.Groups.Add(key, new ErrorGroup(
                    Fingerprint(key), key.Kind, level, title ?? RequestTitle(key.Method!, key.Route!, key.StatusCode, key.Code!),
                    1, now, now, key.Category, key.Kind == ErrorGroupKind.Log ? key.EventId : null, key.ExceptionType,
                    key.Culprit, key.ProjectId, key.Method, key.Route, key.Kind == ErrorGroupKind.Request ? key.StatusCode : null,
                    key.Code, key.Subject));
                _index.Add(key, page);
            }

            page.UpdatedAt = now;
            page.Reports = 0;
        }
    }

    private static string RequestTitle(string method, string route, int statusCode, string code) =>
        string.Create(CultureInfo.InvariantCulture, $"{method} {route} {statusCode} {code}");

    private static string Fingerprint(in GroupKey key)
    {
        var material = key.Kind == ErrorGroupKind.Log
            ? string.Create(CultureInfo.InvariantCulture, $"log|{ServiceName}|{key.Category}|{key.EventId}|{key.Template ?? string.Empty}|{key.ExceptionType ?? string.Empty}|{key.Culprit ?? string.Empty}{(key.Subject is { } subject ? "|" + subject : string.Empty)}")
            : string.Create(CultureInfo.InvariantCulture, $"request|{ServiceName}|{key.ProjectId}|{key.Method}|{key.Route}|{key.StatusCode}|{key.Code}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexStringLower(hash)[..16];
    }

    private readonly struct GroupKey : IEquatable<GroupKey>
    {
        private GroupKey(
            ErrorGroupKind kind,
            string? category,
            int eventId,
            string? template,
            string? exceptionType,
            string? culprit,
            string? projectId,
            string? method,
            string? route,
            int statusCode,
            string? code,
            string? subject)
        {
            Kind = kind;
            Category = category;
            EventId = eventId;
            Template = template;
            ExceptionType = exceptionType;
            Culprit = culprit;
            ProjectId = projectId;
            Method = method;
            Route = route;
            StatusCode = statusCode;
            Code = code;
            Subject = subject;
        }

        public ErrorGroupKind Kind { get; }

        public string? Category { get; }

        public int EventId { get; }

        public string? Template { get; }

        public string? ExceptionType { get; }

        public string? Culprit { get; }

        public string? ProjectId { get; }

        public string? Method { get; }

        public string? Route { get; }

        public int StatusCode { get; }

        public string? Code { get; }

        public string? Subject { get; }

        public static GroupKey ForLog(string category, int eventId, string? template, string? exceptionType, string? culprit, string? subject) =>
            new(ErrorGroupKind.Log, category, eventId, template, exceptionType, culprit, null, null, null, 0, null, subject);

        public static GroupKey ForRequest(string projectId, string method, string route, int statusCode, string code) =>
            new(ErrorGroupKind.Request, null, 0, null, null, null, projectId, method, route, statusCode, code, null);

        public bool Equals(GroupKey other) =>
            Kind == other.Kind
            && EventId == other.EventId
            && StatusCode == other.StatusCode
            && string.Equals(Category, other.Category, StringComparison.Ordinal)
            && string.Equals(Template, other.Template, StringComparison.Ordinal)
            && string.Equals(ExceptionType, other.ExceptionType, StringComparison.Ordinal)
            && string.Equals(Culprit, other.Culprit, StringComparison.Ordinal)
            && string.Equals(ProjectId, other.ProjectId, StringComparison.Ordinal)
            && string.Equals(Method, other.Method, StringComparison.Ordinal)
            && string.Equals(Route, other.Route, StringComparison.Ordinal)
            && string.Equals(Code, other.Code, StringComparison.Ordinal)
            && string.Equals(Subject, other.Subject, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is GroupKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Kind);
            hash.Add(EventId);
            hash.Add(StatusCode);
            hash.Add(Category is null ? 0 : StringComparer.Ordinal.GetHashCode(Category));
            hash.Add(Template is null ? 0 : StringComparer.Ordinal.GetHashCode(Template));
            hash.Add(ExceptionType is null ? 0 : StringComparer.Ordinal.GetHashCode(ExceptionType));
            hash.Add(Culprit is null ? 0 : StringComparer.Ordinal.GetHashCode(Culprit));
            hash.Add(ProjectId is null ? 0 : StringComparer.Ordinal.GetHashCode(ProjectId));
            hash.Add(Method is null ? 0 : StringComparer.Ordinal.GetHashCode(Method));
            hash.Add(Route is null ? 0 : StringComparer.Ordinal.GetHashCode(Route));
            hash.Add(Code is null ? 0 : StringComparer.Ordinal.GetHashCode(Code));
            hash.Add(Subject is null ? 0 : StringComparer.Ordinal.GetHashCode(Subject));
            return hash.ToHashCode();
        }
    }
}
