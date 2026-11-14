using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The engine's own log, written to standard error at the level <see cref="Variable"/> names, and discarded when it
/// names none. It is a diagnostic: the engine's messages carry file names and node identities, so it is off unless a
/// run asks for it, and what it writes stays in the service's journal.
/// </summary>
internal static class EngineLog
{
    /// <summary>The environment variable naming the lowest level written: Trace, Debug, Information, Warning or Error.</summary>
    public const string Variable = "DRIVE_LINUX_ENGINE_LOG";

    /// <param name="output">Where the engine's messages are written.</param>
    /// <param name="level">The lowest level to write, as <see cref="Variable"/> holds it; anything else writes nothing.</param>
    public static ILoggerFactory Factory(TextWriter output, string? level) =>
        Enum.TryParse<LogLevel>(level, ignoreCase: true, out var lowest) && Enum.IsDefined(lowest) && lowest != LogLevel.None
            ? new WriterFactory(output, lowest)
            : NullLoggerFactory.Instance;

    private sealed class WriterFactory(TextWriter output, LogLevel lowest) : ILoggerFactory
    {
        private readonly object _gate = new();

        private TextWriter Output { get; } = output;

        private LogLevel Lowest { get; } = lowest;

        public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("The engine log writes to one output only");

        public void Dispose()
        {
        }

        private sealed class Writer(WriterFactory factory, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= factory.Lowest && logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                var line = $"engine {logLevel} {category}: {formatter(state, exception)}" + (exception is null ? string.Empty : $" | {exception.GetType().Name}: {exception.Message}");

                // Lines from roots passed side by side are written whole, never interleaved.
                lock (factory._gate)
                {
                    factory.Output.WriteLine(line);
                }
            }
        }
    }
}
