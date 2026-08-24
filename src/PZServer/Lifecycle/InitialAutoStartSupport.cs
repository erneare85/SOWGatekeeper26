using System;
using System.Threading.Tasks;

/// <summary>
/// Best-effort reporting for the initial auto-start path in Program.
/// </summary>
public static class InitialAutoStartSupport
{
    /// <summary>
    /// Runs the initial auto-start when enabled and reports the outcome without aborting startup.
    /// </summary>
    public static async Task RunIfEnabledAsync(bool autoStartEnabled)
    {
        if (!autoStartEnabled)
            return;

        await StartAndReportAsync(
            () => ServerUtility.Lifecycle.StartAsync(),
            result => Logger.WriteLog(string.Format(
                "[Program] Initial auto-start outcome: {0}",
                result.Outcome)),
            (exception, context) => Logger.LogException(exception, context));
    }

    /// <summary>
    /// Runs the lifecycle start and reports the outcome without letting logging abort startup.
    /// </summary>
    public static async Task<ServerLifecycleResult> StartAndReportAsync(
        Func<Task<ServerLifecycleResult>> startAsync,
        Action<ServerLifecycleResult> writeOutcomeLog,
        Action<Exception, string> logTechnicalException)
    {
        ServerLifecycleResult result = await startAsync();

        ServerLifecycleAuxiliarySupport.TryRun(
            () => writeOutcomeLog(result),
            "initial auto-start outcome logging");

        if (result.TechnicalException != null)
        {
            ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                logTechnicalException,
                result.TechnicalException,
                "[Program] Initial auto-start failed.");
        }

        return result;
    }
}
