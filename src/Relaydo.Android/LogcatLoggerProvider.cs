using System;
using Microsoft.Extensions.Logging;
using AndroidLog = Android.Util.Log;

namespace Relaydo.Android;

/// <summary>Mirrors log lines to logcat under the tag "Relaydo" (adb logcat -s Relaydo).</summary>
public sealed class LogcatLoggerProvider : ILoggerProvider
{
    private const string Tag = "Relaydo";

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = $"{category}: {formatter(state, exception)}";
            if (exception != null)
            {
                message += Environment.NewLine + exception;
            }
            switch (logLevel)
            {
                case LogLevel.Trace:
                case LogLevel.Debug:
                    AndroidLog.Debug(Tag, message);
                    break;
                case LogLevel.Information:
                    AndroidLog.Info(Tag, message);
                    break;
                case LogLevel.Warning:
                    AndroidLog.Warn(Tag, message);
                    break;
                default:
                    AndroidLog.Error(Tag, message);
                    break;
            }
        }
    }
}
