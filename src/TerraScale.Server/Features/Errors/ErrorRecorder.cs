using System.Collections.Concurrent;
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

    private static readonly GroupKeyComparer Comparer = GroupKeyComparer.Instance;

    private readonly ConcurrentDictionary<GroupKey, Entry> _groups = new(Comparer);
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, int> _projectGroups = [with(StringComparer.Ordinal)];
    private int _requestGroups;
    private bool _infoClosed;
    private long _droppedGroups;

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
        if (_groups.TryGetValue(key, out var existing))
        {
            existing.Touch(Now(), RequestLevel(method, statusCode));
            return;
        }

        Insert(key, RequestLevel(method, statusCode), RequestTitle(method, route, statusCode, code));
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
        if (_groups.TryGetValue(key, out var existing))
        {
            existing.Touch(Now(), level);
            return;
        }

        Insert(key, level, title);
    }

    public ErrorReport CreateReport(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var groups = new List<ErrorGroup>(_groups.Count);
        foreach (var pair in _groups)
        {
            groups.Add(pair.Value.ToGroup());
        }

        groups.Sort(static (left, right) =>
        {
            var byTime = left.FirstAt.CompareTo(right.FirstAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Fingerprint, right.Fingerprint);
        });
        return new ErrorReport(
            ServiceName,
            BootId,
            version,
            Now(),
            Interlocked.Read(ref _droppedGroups),
            groups);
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

    private void Insert(GroupKey key, ErrorLevel level, string title)
    {
        var now = Now();
        lock (_gate)
        {
            if (_groups.TryGetValue(key, out var existing))
            {
                existing.Touch(now, level);
                return;
            }

            if (!MakeRoom(key, level))
            {
                Interlocked.Increment(ref _droppedGroups);
                return;
            }

            var entry = new Entry(key, level, title, Fingerprint(key), now);
            _groups[key] = entry;
            if (key.ProjectId is { } projectId)
            {
                _requestGroups++;
                _projectGroups[projectId] = _projectGroups.GetValueOrDefault(projectId) + 1;
            }
        }
    }

    private bool MakeRoom(in GroupKey key, ErrorLevel level)
    {
        if (level == ErrorLevel.Info && _infoClosed && key.ProjectId is not null)
        {
            return false;
        }

        if (key.ProjectId is { } projectId
            && _projectGroups.GetValueOrDefault(projectId) >= MaxProjectGroups
            && (level == ErrorLevel.Info || !EvictInfoGroup(projectId)))
        {
            return false;
        }

        if (key.ProjectId is not null && _requestGroups >= MaxRequestGroups && (level == ErrorLevel.Info || !EvictInfoGroup(null)))
        {
            return false;
        }

        return _groups.Count < MaxGroups || (level != ErrorLevel.Info && EvictInfoGroup(null));
    }

    private bool EvictInfoGroup(string? projectId)
    {
        _infoClosed = true;
        foreach (var pair in _groups)
        {
            if (pair.Value.Level == ErrorLevel.Info && pair.Key.ProjectId is { } owner && (projectId is null || owner == projectId))
            {
                _groups.TryRemove(pair.Key, out _);
                _requestGroups--;
                _projectGroups[owner]--;
                return true;
            }
        }

        return false;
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

    private sealed class GroupKeyComparer : IEqualityComparer<GroupKey>
    {
        public static readonly GroupKeyComparer Instance = new();

        public bool Equals(GroupKey x, GroupKey y) => x.Equals(y);

        public int GetHashCode(GroupKey obj) => obj.GetHashCode();
    }

    private sealed class Entry
    {
        private int _level;
        private long _count;
        private long _firstAt;
        private long _lastAt;

        public Entry(in GroupKey key, ErrorLevel level, string title, string fingerprint, long now)
        {
            Kind = key.Kind;
            _level = (int)level;
            Title = title;
            Fingerprint = fingerprint;
            Category = key.Category;
            EventId = key.Kind == ErrorGroupKind.Log ? key.EventId : null;
            ExceptionType = key.ExceptionType;
            Culprit = key.Culprit;
            ProjectId = key.ProjectId;
            Method = key.Method;
            Route = key.Route;
            StatusCode = key.Kind == ErrorGroupKind.Request ? key.StatusCode : null;
            Code = key.Code;
            Subject = key.Subject;
            _count = 1;
            _firstAt = now;
            _lastAt = now;
        }

        public ErrorGroupKind Kind { get; }

        public ErrorLevel Level => (ErrorLevel)Volatile.Read(ref _level);

        public string Title { get; }

        public string Fingerprint { get; }

        public string? Category { get; }

        public int? EventId { get; }

        public string? ExceptionType { get; }

        public string? Culprit { get; }

        public string? ProjectId { get; }

        public string? Method { get; }

        public string? Route { get; }

        public int? StatusCode { get; }

        public string? Code { get; }

        public string? Subject { get; }

        public void Touch(long now, ErrorLevel level)
        {
            var previous = Volatile.Read(ref _level);
            while ((int)level > previous)
            {
                var observed = Interlocked.CompareExchange(ref _level, (int)level, previous);
                if (observed == previous)
                {
                    break;
                }

                previous = observed;
            }

            Interlocked.Increment(ref _count);
            Interlocked.Exchange(ref _lastAt, now);
        }

        public ErrorGroup ToGroup() => new(
            Fingerprint,
            Kind,
            Level,
            Title,
            Interlocked.Read(ref _count),
            Interlocked.Read(ref _firstAt),
            Interlocked.Read(ref _lastAt),
            Category,
            EventId,
            ExceptionType,
            Culprit,
            ProjectId,
            Method,
            Route,
            StatusCode,
            Code,
            Subject);
    }
}
