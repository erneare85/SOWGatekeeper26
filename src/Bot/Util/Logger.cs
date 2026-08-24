using System;
using System.IO;

public static class Logger
{
    public static string LogFile { get; set; } = ".\\pzbot.log";

    /// <summary>
    /// Returns the ISO-8601 timestamp used by the logger core.
    /// </summary>
    public static string GetLoggingDate()
    {
        return DateTimeOffset.Now.ToString("o");
    }

    /// <summary>
    /// Appends a sanitized log line. Known secret literals are redacted before persistence.
    /// </summary>
    /// <param name="text">Message to log.</param>
    /// <param name="knownSecrets">Optional secret literals to redact from the message.</param>
    public static void WriteLog(string text, params string[] knownSecrets)
    {
        LoggerCore.AppendTextLine(LogFile, text, knownSecrets);
    }

    /// <summary>
    /// Persists exception details without failing when stack trace data is unavailable.
    /// </summary>
    /// <param name="ex">Exception to record.</param>
    /// <param name="additional_msg">Optional extra context.</param>
    /// <param name="knownSecrets">Optional secret literals to redact from logged text.</param>
    public static void LogException(Exception ex, string additional_msg = "", params string[] knownSecrets)
    {
        LoggerCore.AppendException(LogFile, ex, additional_msg, knownSecrets);
    }

    /// <summary>
    /// Best-effort logging that never throws to callers.
    /// </summary>
    public static void TryWriteLog(string text, params string[] knownSecrets)
    {
        try
        {
            WriteLog(text, knownSecrets);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Best-effort exception logging that never throws to callers.
    /// </summary>
    public static void TryLogException(Exception ex, string additionalMessage = "", params string[] knownSecrets)
    {
        try
        {
            LogException(ex, additionalMessage, knownSecrets);
        }
        catch
        {
        }
    }
}
