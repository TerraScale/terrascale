using Microsoft.Extensions.Logging;
using TerraScale.Server.Features.Consistency;

namespace TerraScale.Server.Features.Errors;

public sealed class ErrorRecorderLoggerProvider(ErrorRecorder recorder) : ILoggerProvider
{
    [ThreadStatic]
    private static bool _recording;

    public ILogger CreateLogger(string categoryName)
    {
        ArgumentNullException.ThrowIfNull(categoryName);
        return new RecorderLogger(recorder, categoryName);
    }

    public void Dispose()
    {
    }

    private sealed class RecorderLogger(ErrorRecorder recorder, string category) : ILogger
    {
        private readonly bool _watchesCopies = category == typeof(StrongAuthority).FullName;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel is LogLevel.Warning or LogLevel.Error or LogLevel.Critical || (logLevel is LogLevel.Information && _watchesCopies);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var watched = _watchesCopies && eventId.Id is (7606 or 7610);
            if (!IsEnabled(logLevel) || _recording || (logLevel is LogLevel.Information && !watched))
            {
                return;
            }

            _recording = true;
            try
            {
                var level = logLevel switch
                {
                    LogLevel.Information => ErrorLevel.Info,
                    LogLevel.Warning => ErrorLevel.Warning,
                    LogLevel.Error => ErrorLevel.Error,
                    LogLevel.Critical => ErrorLevel.Critical,
                    _ => (ErrorLevel?)null,
                };
                if (level is not { } mapped)
                {
                    return;
                }

                var template = ExtractTemplate(state) ?? "unknown";
                var exceptionType = exception is null ? null : exception.GetType().FullName ?? exception.GetType().Name;
                var culprit = FindCulprit(exception);
                recorder.RecordLog(mapped, category, eventId.Id, template, exceptionType, culprit, watched ? Value(state, "DatabaseKey") : null);
            }
            catch
            {
            }
            finally
            {
                _recording = false;
            }
        }
    }

    private static string? ExtractTemplate<TState>(TState state) => Value(state, "{OriginalFormat}");

    private static string? Value<TState>(TState state, string name)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
        {
            return null;
        }

        for (var i = 0; i < values.Count; i++)
        {
            var pair = values[i];
            if (string.Equals(pair.Key, name, StringComparison.Ordinal))
            {
                return pair.Value as string;
            }
        }

        return null;
    }

    private static string? FindCulprit(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (FindCulprit(current.StackTrace) is { } culprit)
            {
                return culprit;
            }
        }

        return null;
    }

    private static string? FindCulprit(string? stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace))
        {
            return null;
        }

        var remaining = stackTrace.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            remaining = newline < 0 ? ReadOnlySpan<char>.Empty : remaining[(newline + 1)..];
            line = line.Trim();
            if (line.StartsWith("at ", StringComparison.Ordinal))
            {
                line = line[3..];
            }

            if (!line.StartsWith("TerraScale.", StringComparison.Ordinal))
            {
                continue;
            }

            var inIndex = line.IndexOf(" in ", StringComparison.Ordinal);
            if (inIndex > 0)
            {
                line = line[..inIndex];
            }

            return line.ToString();
        }

        return null;
    }
}
