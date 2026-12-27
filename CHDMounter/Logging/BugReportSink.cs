using System.Globalization;
using CHDMounter.Services;
using Serilog.Core;
using Serilog.Events;

namespace CHDMounter.Logging;

/// <summary>
///     A Serilog sink that forwards warning-level and above log events to the bug report client.
/// </summary>
public class BugReportSink : ILogEventSink
{
    /// <summary>
    ///     Processes a log event, forwarding warnings and errors to the remote bug report API.
    /// </summary>
    /// <param name="logEvent">The log event to process.</param>
    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Level < LogEventLevel.Warning)
            return;

        var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
        if (IsExpectedEnvironmentMessage(message))
            return;

        if (logEvent.Exception is not null)
            _ = Task.Run(() => BugReportClient.SendException(logEvent.Exception, message));
        else if (logEvent.Level >= LogEventLevel.Error)
            _ = Task.Run(() => BugReportClient.SendError(message, null));
        else
            _ = Task.Run(() => BugReportClient.SendWarning(message));
    }

    /// <summary>
    ///     Determines whether a log message describes an expected environment failure that is
    ///     already surfaced to the user and must not be filed as an application bug.
    /// </summary>
    /// <param name="message">The rendered log message.</param>
    /// <returns>
    ///     <c>true</c> when the message is a known third-party diagnostic for an environmental
    ///     failure; otherwise, <c>false</c>.
    /// </returns>
    internal static bool IsExpectedEnvironmentMessage(string message)
    {
        // LibFuseSharp 1.0.1 and earlier log fuse_loop ENODEV (-19) at Error level when the FUSE
        // device closes before the session initializes (for example macFUSE's file system
        // extension is disabled or the mount was cancelled). FuseMountService surfaces this as a
        // user error, so it must not generate a bug report. It used to file five identical
        // reports per mount attempt (one per fallback mount point). LibFuseSharp 1.0.2+ logs
        // this environment condition at Information level; this filter protects 1.0.1 consumers.
        return message.StartsWith("fuse_loop failed with -19", StringComparison.Ordinal);
    }
}