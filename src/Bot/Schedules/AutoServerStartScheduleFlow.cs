using System;
using System.Threading.Tasks;

/// <summary>
/// Executes scheduled auto-start without letting Discord or logging block the lifecycle operation.
/// </summary>
public sealed class AutoServerStartScheduleFlow
{
    /// <summary>
    /// Attempts auto-start when enabled and allowed, reporting the outcome best-effort.
    /// </summary>
    public async Task<ServerLifecycleResult> ExecuteAsync(AutoServerStartScheduleContext context)
    {
        if (!context.IsAutoStartEnabled())
            return null;

        if (!context.CanStartServer())
        {
            ServerLifecycleAuxiliarySupport.TryRun(
                () => context.WriteLog("[AutoServerStart Schedule] Either server is running or backup creator is running. Skipping..."),
                "auto-start skip logging");
            return null;
        }

        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            context.WriteLogAsync,
            "[AutoServerStart Schedule] Pre-start logging failed.",
            context.LogAuxiliaryFailure);

        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            context.SendDiscordNotificationAsync,
            "[AutoServerStart Schedule] Pre-start Discord notification failed.",
            context.LogAuxiliaryFailure);

        ServerLifecycleResult result = await context.StartAsync();

        ServerLifecycleAuxiliarySupport.TryRun(
            () => context.WriteLog(string.Format(
                "[AutoServerStart Schedule] Start outcome: {0}",
                result.Outcome)),
            "auto-start outcome logging");

        if (result.TechnicalException != null)
        {
            ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                context.LogTechnicalException,
                result.TechnicalException,
                "[AutoServerStart Schedule] Start failed.");
        }

        return result;
    }
}

/// <summary>
/// Injectable collaborators for the scheduled auto-start flow.
/// </summary>
public sealed class AutoServerStartScheduleContext
{
    public Func<bool> IsAutoStartEnabled { get; set; }

    public Func<bool> CanStartServer { get; set; }

    public Func<Task<ServerLifecycleResult>> StartAsync { get; set; }

    public Func<Task> WriteLogAsync { get; set; }

    public Action<string> WriteLog { get; set; }

    public Func<Task> SendDiscordNotificationAsync { get; set; }

    public Action<Exception, string> LogTechnicalException { get; set; }

    public Action<string> LogAuxiliaryFailure { get; set; }
}
