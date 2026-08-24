using System;
using System.Threading.Tasks;

/// <summary>
/// Presents verified PZ command results to Discord without leaking technical details.
/// </summary>
public sealed class PzServerCommandPresenter
{
    /// <summary>
    /// Presents a PZ command result with honest reactions and best-effort audit logging.
    /// </summary>
    public async Task PresentAsync(
        PzServerCommandResult result,
        string operation,
        string actor,
        ulong? guildId,
        ulong? channelId,
        Func<Task> addSuccessReactionAsync,
        Func<Task> addFailureReactionAsync,
        Func<string, Task> sendChannelMessageAsync,
        Action<string> writeAuditLog = null,
        int? freeTextLength = null,
        string[] knownSecrets = null)
    {
        if (result == null)
            result = new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure);

        if (result.IsSuccess)
            await RunAuxiliaryAsync(addSuccessReactionAsync, operation, "success reaction");
        else
        {
            await RunAuxiliaryAsync(addFailureReactionAsync, operation, "failure reaction");
            await RunAuxiliaryAsync(
                () => sendChannelMessageAsync(GetSafeDiscordMessage(result)),
                operation,
                "failure message");
        }

        string outcome = MapOutcome(result.Outcome);
        string failureCategory = result.IsSuccess ? null : result.Outcome.ToString();
        OperationAuditLogger.TryLogOperationOutcome(
            operation,
            outcome,
            "discord_command",
            failureCategory,
            actor,
            guildId,
            channelId,
            freeTextLength);

        if (result.IsSuccess)
        {
            TryWriteAuditLog(
                writeAuditLog,
                string.Format("[PZServerCommand - {0}] Caller: {1}", operation, actor),
                operation,
                knownSecrets);
        }
        else if (result.TechnicalException != null)
        {
            TryLogTechnicalFailure(result.TechnicalException, operation, knownSecrets);
        }
    }

    /// <summary>
    /// Maps typed outcomes to localized Discord messages.
    /// </summary>
    public static string GetSafeDiscordMessage(PzServerCommandResult result)
    {
        switch (result?.Outcome)
        {
            case PzServerCommandOutcome.ServerNotRunning:
                return Localization.Get("warn_server_not_running");
            case PzServerCommandOutcome.InvalidInput:
                return Localization.Get("disc_cmd_pz_invalid_input");
            case PzServerCommandOutcome.WriteFailed:
                return Localization.Get("disc_cmd_pz_write_failed");
            default:
                return Localization.Get("disc_cmd_pz_unexpected_failure");
        }
    }

    private static string MapOutcome(PzServerCommandOutcome outcome)
    {
        switch (outcome)
        {
            case PzServerCommandOutcome.Succeeded:
                return "succeeded";
            case PzServerCommandOutcome.ServerNotRunning:
                return "server_not_running";
            case PzServerCommandOutcome.InvalidInput:
                return "invalid_input";
            case PzServerCommandOutcome.WriteFailed:
                return "write_failed";
            default:
                return "unexpected_failure";
        }
    }

    private static async Task RunAuxiliaryAsync(Func<Task> stepAsync, string operation, string stepName)
    {
        if (stepAsync == null)
            return;

        try
        {
            await stepAsync();
        }
        catch (Exception ex)
        {
            OperationAuditLogger.TryLogOperationOutcome(
                operation,
                "auxiliary_failed",
                "discord_command",
                stepName);
            TryLogTechnicalFailure(ex, operation + "." + stepName, null);
        }
    }

    private static void TryWriteAuditLog(Action<string> writeAuditLog, string message, string operation, string[] knownSecrets)
    {
        try
        {
            if (writeAuditLog != null)
                writeAuditLog(message);
            else
                Logger.WriteLog(message);
        }
        catch (Exception ex)
        {
            TryLogTechnicalFailure(ex, operation + ".audit_log", knownSecrets);
        }
    }

    private static void TryLogTechnicalFailure(Exception exception, string operation, string[] knownSecrets)
    {
        try
        {
            Logger.LogException(exception, "[PZServerCommand] operation=" + operation, knownSecrets ?? Array.Empty<string>());
        }
        catch
        {
        }
    }
}
