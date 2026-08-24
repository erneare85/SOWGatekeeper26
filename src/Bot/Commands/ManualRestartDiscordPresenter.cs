using System;
using System.Threading.Tasks;

/// <summary>
/// Presents manual restart command results with best-effort auxiliary steps.
/// </summary>
public sealed class ManualRestartDiscordPresenter
{
    private readonly Action<Exception, string> logTechnicalException;
    private readonly Action<string> logAuxiliaryFailure;

    /// <summary>
    /// Creates a presenter with production logging defaults or injectable collaborators for tests.
    /// </summary>
    public ManualRestartDiscordPresenter(
        Action<Exception, string> logTechnicalException = null,
        Action<string> logAuxiliaryFailure = null)
    {
        this.logTechnicalException = logTechnicalException
            ?? ((exception, context) => Logger.TryLogException(exception, context));
        this.logAuxiliaryFailure = logAuxiliaryFailure
            ?? (message => Logger.TryWriteLog(message));
    }

    /// <summary>
    /// Presents restart command feedback without letting auxiliary failures change the primary outcome.
    /// </summary>
    public async Task PresentAsync(
        ManualRestartCommandFlow.RestartOperationResult result,
        string operation,
        uint? restartInMinutes,
        Func<Task> addSuccessReactionAsync,
        Func<Task> addFailureReactionAsync,
        Func<string, Task> sendChannelMessageAsync,
        Func<Task> sendWarningMessageAsync,
        Action writeTextLog,
        string actor,
        ulong? guildId,
        ulong? channelId,
        uint? requestedMinutes = null)
    {
        if (!result.PrimarySucceeded)
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                addFailureReactionAsync,
                "[PZServerCommand - " + operation + "] Failure reaction failed.",
                logAuxiliaryFailure);
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => sendChannelMessageAsync(Localization.Get("disc_cmd_pz_unexpected_failure")),
                "[PZServerCommand - " + operation + "] Failure message failed.",
                logAuxiliaryFailure);

            if (result.PrimaryException != null)
            {
                ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                    logTechnicalException,
                    result.PrimaryException,
                    "[PZServerCommand - " + operation + "] Primary mutation failed.");
            }

            TryWriteAudit(operation, result, actor, guildId, channelId);
            return;
        }

        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            addSuccessReactionAsync,
            "[PZServerCommand - " + operation + "] Success reaction failed.",
            logAuxiliaryFailure);

        string normalMessage = operation == "initiate_restart" && restartInMinutes.HasValue
            ? Localization.Get("disc_cmd_initiate_restart_info_disc_msg").KeyFormat(("minutes", restartInMinutes.Value))
            : Localization.Get("disc_cmd_abort_restart_ok_disc");
        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            () => sendChannelMessageAsync(normalMessage),
            "[PZServerCommand - " + operation + "] Success message failed.",
            logAuxiliaryFailure);

        if (result.AuditOutcome == "succeeded_with_warning")
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                sendWarningMessageAsync,
                "[PZServerCommand - " + operation + "] Warning message failed.",
                logAuxiliaryFailure);

            if (result.AuxiliaryResult?.TechnicalException != null)
            {
                ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                    logTechnicalException,
                    result.AuxiliaryResult.TechnicalException,
                    "[PZServerCommand - " + operation + "] auxiliary server message failed.");
            }
        }

        TryWriteAudit(operation, result, actor, guildId, channelId);
        ServerLifecycleAuxiliarySupport.TryRun(writeTextLog, operation + " text logging");
    }

    private static void TryWriteAudit(
        string operation,
        ManualRestartCommandFlow.RestartOperationResult result,
        string actor,
        ulong? guildId,
        ulong? channelId)
    {
        try
        {
            OperationAuditLogger.TryLogOperationOutcome(
                operation,
                result.AuditOutcome,
                "discord_command",
                result.FailureCategory,
                actor,
                guildId,
                channelId);
        }
        catch
        {
        }
    }
}
