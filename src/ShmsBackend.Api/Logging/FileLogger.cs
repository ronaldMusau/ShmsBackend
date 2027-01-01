using System.Collections.Concurrent;
using System.Text;

namespace ShmsBackend.Api.Logging;

/// <summary>Settings for the daily log files (section "FileLogging" in appsettings; every value is optional).</summary>
public sealed class FileLoggingOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Folder for the files. Relative paths are under the API's content root.</summary>
    public string Directory { get; set; } = "logs";
    /// <summary>Lowest level written. Defaults: Information on a developer machine, Warning elsewhere.</summary>
    public LogLevel? MinimumLevel { get; set; }
    /// <summary>Files older than this many days are deleted.</summary>
    public int RetainDays { get; set; } = 14;
}

/// <summary>
/// Writes the API log to one file per Nairobi day (logs\api-2027-01-01.log) as well as the console, so a whole day
/// can be opened and searched (the console window keeps only the last lines; Ronald, 1 Jan 2027).
/// No extra package. Every email address and Kenyan phone number is masked on the way in (LogMask.Scrub), the SQL
/// log has no parameter values (sensitive data logging is off), and passwords, keys and PINs are never logged.
/// The per-query SQL lines are left out of the file: they are noise and fill it in minutes.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly FileLoggingOptions _options;
    private readonly LogLevel _minimum;
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private string? _writerDay;

    public FileLoggerProvider(FileLoggingOptions options, string contentRoot, bool isDevelopment)
    {
        _options = options;
        _minimum = options.MinimumLevel ?? (isDevelopment ? LogLevel.Information : LogLevel.Warning);
        _directory = Path.IsPathRooted(options.Directory) ? options.Directory : Path.Combine(contentRoot, options.Directory);
        System.IO.Directory.CreateDirectory(_directory);
        DeleteOldFiles();
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(c, this));

    internal bool IsEnabled(string category, LogLevel level)
    {
        if (level == LogLevel.None || level < _minimum) return false;
        // Per-query SQL lines stay on the console only; EF warnings and errors still go to the file.
        if (level < LogLevel.Warning && category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)) return false;
        // Routine hosting chatter (request start/end at Information) is already covered by our LoggingMiddleware.
        if (level < LogLevel.Warning && category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)) return false;
        return true;
    }

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var eat = ShmsBackend.Api.Utilities.Eat.Now;
        var line = new StringBuilder()
            .Append(eat.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ')
            .Append(Short(level)).Append(' ')
            .Append(category).Append(": ")
            .Append(ShmsBackend.Api.Common.LogMask.Scrub(message).Replace("\r", " ").Replace("\n", " "));
        // The file is kept for days: every email address and phone number is masked, even in exception text.
        if (exception != null) line.Append(Environment.NewLine).Append(ShmsBackend.Api.Common.LogMask.Scrub(exception.ToString()));

        lock (_gate)
        {
            try
            {
                var day = eat.ToString("yyyy-MM-dd");
                if (_writer == null || _writerDay != day)
                {
                    _writer?.Dispose();
                    _writer = new StreamWriter(new FileStream(Path.Combine(_directory, $"api-{day}.log"),
                        FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                    if (_writerDay != null) DeleteOldFiles();
                    _writerDay = day;
                }
                _writer.WriteLine(line.ToString());
            }
            catch
            {
                // A full or locked disk must never stop the API; the console still has the line.
            }
        }
    }

    private void DeleteOldFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _options.RetainDays));
            foreach (var f in System.IO.Directory.GetFiles(_directory, "api-*.log"))
                if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
        }
        catch { /* best effort */ }
    }

    private static string Short(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRC", LogLevel.Debug => "DBG", LogLevel.Information => "INF",
        LogLevel.Warning => "WRN", LogLevel.Error => "ERR", LogLevel.Critical => "CRT", _ => "???"
    };

    public void Dispose()
    {
        lock (_gate) { _writer?.Dispose(); _writer = null; }
    }

    private sealed class FileLogger(string category, FileLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(category, logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
