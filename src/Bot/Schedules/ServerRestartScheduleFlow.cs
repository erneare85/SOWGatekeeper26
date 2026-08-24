using System;
using System.Threading.Tasks;

/// <summary>
/// Executes the scheduled server restart while always rearming the schedule interval.
/// </summary>
public sealed class ServerRestartScheduleFlow
{
    /// <summary>
    /// Runs the scheduled restart flow and restores the configured interval in all outcomes.
    /// </summary>
    public async Task<ServerLifecycleResult> ExecuteAsync(ServerRestartScheduleContext context)
    {
        bool intervalSuspended = false;

        try
        {
            if (!context.IsServerRunning())
            {
                await ServerLifecycleAuxiliarySupport.TryRunAsync(
                    () => context.SendLogChannelMessageAsync(context.Localize("sch_serverrestart_server_not_running")),
                    "[Server Restart Schedule] Not-running notification failed.",
                    context.LogAuxiliaryFailure);

                ServerLifecycleAuxiliarySupport.TryRun(
                    () => context.WriteLog("[Server Restart Schedule] Server is not running. Skipping restart."),
                    "schedule skip logging");

                return null;
            }

            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => context.SendLogChannelMessageAsync(context.Localize("sch_serverrestart_restart_text")),
                "[Server Restart Schedule] Log restart notice failed.",
                context.LogAuxiliaryFailure);

            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => context.SendPublicChannelMessageAsync(context.Localize("sch_serverrestart_restart_text")),
                "[Server Restart Schedule] Public restart notice failed.",
                context.LogAuxiliaryFailure);

            context.SuspendInterval();
            intervalSuspended = true;

            ServerLifecycleResult restartResult = await context.RestartAsync();

            ServerLifecycleAuxiliarySupport.TryRun(
                () => context.WriteLog(ServerRestartScheduleMessages.FormatOutcomeLog(restartResult)),
                "schedule outcome logging");

            if (restartResult.TechnicalException != null)
            {
                ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                    context.LogTechnicalException,
                    restartResult.TechnicalException,
                    "[Server Restart Schedule] Restart failed.");
            }

            string resultKey = ServerRestartScheduleMessages.GetResultMessageKey(restartResult);
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => context.SendLogChannelMessageAsync(context.Localize(resultKey)),
                "[Server Restart Schedule] Result notification failed.",
                context.LogAuxiliaryFailure);

            return restartResult;
        }
        finally
        {
            if (intervalSuspended)
            {
                ServerLifecycleAuxiliarySupport.TryRun(
                    context.RestoreInterval,
                    "schedule interval restore");
            }
        }
    }
}

/// <summary>
/// Injectable collaborators for the scheduled server restart flow.
/// </summary>
public sealed class ServerRestartScheduleContext
{
    public Func<bool> IsServerRunning { get; set; }

    public Func<Task<ServerLifecycleResult>> RestartAsync { get; set; }

    public Action SuspendInterval { get; set; }

    public Action RestoreInterval { get; set; }

    public Func<string, string> Localize { get; set; }

    public Func<string, Task> SendLogChannelMessageAsync { get; set; }

    public Func<string, Task> SendPublicChannelMessageAsync { get; set; }

    public Action<string> WriteLog { get; set; }

    public Action<Exception, string> LogTechnicalException { get; set; }

    public Action<string> LogAuxiliaryFailure { get; set; }
}

/// <summary>
/// Maps scheduled restart results to safe localization keys.
/// </summary>
public static class ServerRestartScheduleMessages
{
    /// <summary>
    /// Returns the localization key for the scheduled restart result notification.
    /// </summary>
    public static string GetResultMessageKey(ServerLifecycleResult result)
    {
        if (!result.IsSuccess)
        {
            if (result.RestartMetadata != null
                && result.RestartMetadata.PreviousStopPhase == ServerLifecycleStopPhase.ForceKill
                && result.RestartMetadata.ReplacementAttempted)
            {
                return "sch_serverrestart_result_fail_after_force_kill";
            }

            return "sch_serverrestart_result_fail";
        }

        if (result.Outcome == ServerLifecycleOutcome.RestartSucceededAfterForceKill)
            return "sch_serverrestart_result_ok_force_kill";

        return "sch_serverrestart_result_ok";
    }

    /// <summary>
    /// Builds a safe schedule log line that preserves restart metadata without technical exception text.
    /// </summary>
    public static string FormatOutcomeLog(ServerLifecycleResult result)
    {
        if (result.RestartMetadata == null)
        {
            return string.Format(
                "[Server Restart Schedule] Restart outcome: {0}",
                result.Outcome);
        }

        return string.Format(
            "[Server Restart Schedule] Restart outcome: {0}; previous stop: {1}; previous terminated: {2}; replacement attempted: {3}",
            result.Outcome,
            result.RestartMetadata.PreviousStopPhase,
            result.RestartMetadata.PreviousInstanceTerminated,
            result.RestartMetadata.ReplacementAttempted);
    }
}
