namespace CHDMounter.Models;

/// <summary>
///     Represents a single log entry displayed in the application's log view.
/// </summary>
public class LogEntry
{
    /// <summary>
    ///     Gets the date and time when the log entry was created.
    ///     Defaults to <see cref="DateTime.Now" /> (local time) for display in the UI.
    /// </summary>
    public DateTime Timestamp { get; init; } = DateTime.Now;

    /// <summary>
    ///     Gets the log message text.
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    ///     Gets a value indicating whether this log entry represents an error.
    /// </summary>
    public bool IsError { get; init; }
}