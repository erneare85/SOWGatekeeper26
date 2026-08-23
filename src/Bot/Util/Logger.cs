using System;
using System.IO;

public static class Logger
{
    public static string LogFile { get; set; } = ".\\pzbot.log";

    public static string GetLoggingDate()
    {
        return DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
    }

    /// <summary>
    /// Appends a sanitized log line. Known secret literals are redacted before persistence.
    /// </summary>
    /// <param name="text">Message to log.</param>
    /// <param name="knownSecrets">Optional secret literals to redact from the message.</param>
    public static void WriteLog(string text, params string[] knownSecrets)
    {
        string sanitizedText = SecretSanitizer.RedactKnownSecrets(text, knownSecrets);
        var file = File.AppendText(LogFile);
        file.WriteLine("["+GetLoggingDate()+"] " + sanitizedText);
        file.Close();
    }

    /// <summary>
    /// Persists exception details without failing when stack trace data is unavailable.
    /// </summary>
    /// <param name="ex">Exception to record.</param>
    /// <param name="additional_msg">Optional extra context.</param>
    /// <param name="knownSecrets">Optional secret literals to redact from logged text.</param>
    public static void LogException(Exception ex, string additional_msg="", params string[] knownSecrets)
    {
        string stackTrace = ex.StackTrace == null ? "(none)" : ex.StackTrace.Trim();
        string message = SecretSanitizer.RedactKnownSecrets(ex.Message, knownSecrets);
        string extra = SecretSanitizer.RedactKnownSecrets(additional_msg, knownSecrets);

        string ex_msg = "\n---------------\n" +
                        "Exception: "+ex.GetType().FullName +
                        "\nMessage: "+message +
                        "\nStack trace: "+stackTrace +
                        "\nDate: "+ GetLoggingDate() +
                        "\nBot: "+ Application.BotDisplayName +
                        "\nBot Version: "+ Application.BotVersion +
                        (extra != "" ? "\n"+extra : "") +
                        "\n---------------\n";
        File.AppendAllText(LogFile, ex_msg);
    }
}
