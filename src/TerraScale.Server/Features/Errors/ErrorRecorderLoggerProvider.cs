using Microsoft.Extensions.Logging;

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
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel is LogLevel.Warning or LogLevel.Error or LogLevel.Critical;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || _recording)
            {
                return;
            }

            _recording = true;
            try
            {
                var level = logLevel switch
                {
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
                recorder.RecordLog(mapped, category, eventId.Id, template, exceptionType, culprit);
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

    private static string? ExtractTemplate<TState>(TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
        {
            return null;
        }

        for (var i = 0; i < values.Count; i++)
        {
            var pair = values[i];
            if (string.Equals(pair.Key, "{OriginalFormat}", StringComparison.Ordinal))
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
