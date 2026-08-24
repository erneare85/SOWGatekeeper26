using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Emits safe startup diagnostics to console and log without blocking exit codes.
/// </summary>
public static class StartupReporter
{
    /// <summary>
    /// Reports preflight diagnostics using console and best-effort file logging.
    /// </summary>
    public static void ReportPreflight(StartupPreflightResult result)
    {
        if (result == null)
            return;

        foreach (StartupDiagnostic diagnostic in result.Diagnostics)
            WriteDiagnostic(diagnostic);

        if (result.State == StartupPreflightState.Fatal && result.ExitCode.HasValue)
        {
            WriteLine(
                string.Format(
                    "Startup failed with exit code {0} ({1}).",
                    (int)result.ExitCode.Value,
                    result.ExitCode.Value));
        }
        else if (result.State == StartupPreflightState.SetupRequired)
        {
            WriteLine("Startup requires initial Discord configuration. Schedules and auto-start remain disabled until configuration is complete and the bot is restarted.");
        }
    }

    /// <summary>
    /// Reports an unexpected startup failure.
    /// </summary>
    public static void ReportUnexpected(Exception exception)
    {
        WriteLine("Startup failed due to an unexpected error.");
        if (exception != null)
            StartupSafeLogger.LogTechnical(exception, "startup.unexpected", "Startup", "Startup unexpected failure");
    }

    private static void WriteDiagnostic(StartupDiagnostic diagnostic)
    {
        if (diagnostic == null)
            return;

        StringBuilder builder = new StringBuilder();
        builder.Append('[').Append(diagnostic.Code).Append("] ");
        if (!string.IsNullOrEmpty(diagnostic.FieldOrComponent))
            builder.Append(diagnostic.FieldOrComponent).Append(": ");
        builder.Append(diagnostic.SafeMessage);
        WriteLine(builder.ToString());

        if (diagnostic.TechnicalException != null)
            StartupSafeLogger.LogTechnical(
                diagnostic.TechnicalException,
                diagnostic.Code,
                diagnostic.FieldOrComponent,
                "Startup diagnostic technical detail");
    }

    private static void WriteLine(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch
        {
        }

        try
        {
            Logger.WriteLog("[Startup] " + message);
        }
        catch
        {
        }
    }
}
