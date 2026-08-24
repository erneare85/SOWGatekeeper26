using System;

/// <summary>
/// Writes startup technical details without exception messages, paths or secret content.
/// </summary>
public static class StartupSafeLogger
{
    /// <summary>
    /// Optional test hook for the technical log sink.
    /// </summary>
    public static Action<string, string, string, string> TechnicalLogSink { get; set; }

    /// <summary>
    /// Logs a safe technical record for startup failures.
    /// </summary>
    public static void LogTechnical(Exception exception, string diagnosticCode, string fieldOrComponent, string context)
    {
        string exceptionType = exception?.GetType().FullName ?? "Unknown";
        OperationCorrelationScope scope = OperationCorrelationContext.Current;
        string correlationSuffix = scope == null
            ? string.Empty
            : " correlation_id=" + scope.CorrelationId;
        string safeLine = string.Format(
            "[Startup] {0} code={1} component={2} exceptionType={3}{4}",
            context,
            diagnosticCode ?? "unknown",
            fieldOrComponent ?? string.Empty,
            exceptionType,
            correlationSuffix);

        try
        {
            if (TechnicalLogSink != null)
            {
                TechnicalLogSink(diagnosticCode, fieldOrComponent, context, exceptionType);
                return;
            }

            Logger.WriteLog(safeLine);
        }
        catch
        {
            try
            {
                Console.Error.WriteLine(safeLine);
            }
            catch
            {
            }
        }
    }
}
