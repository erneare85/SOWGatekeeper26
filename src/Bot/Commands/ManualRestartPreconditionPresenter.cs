using System;
using System.Threading.Tasks;

/// <summary>
/// Presents manual restart precondition failures with isolated auxiliary steps.
/// </summary>
public sealed class ManualRestartPreconditionPresenter
{
    private readonly Action<string> logAuxiliaryFailure;

    /// <summary>
    /// Creates a presenter with production logging defaults or injectable collaborators for tests.
    /// </summary>
    public ManualRestartPreconditionPresenter(Action<string> logAuxiliaryFailure = null)
    {
        this.logAuxiliaryFailure = logAuxiliaryFailure
            ?? (message => Logger.TryWriteLog(message));
    }

    /// <summary>
    /// Presents a precondition failure without success text logs or primary mutation side effects.
    /// </summary>
    public async Task PresentAsync(
        string operation,
        string outcome,
        string messageKey,
        Func<Task> addFailureReactionAsync,
        Func<string, Task> sendChannelMessageAsync,
        string actor,
        ulong? guildId,
        ulong? channelId)
    {
        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            addFailureReactionAsync,
            "[PZServerCommand - " + operation + "] Precondition failure reaction failed.",
            logAuxiliaryFailure);
        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            () => sendChannelMessageAsync(Localization.Get(messageKey)),
            "[PZServerCommand - " + operation + "] Precondition failure message failed.",
            logAuxiliaryFailure);

        string failureCategory = outcome == "invalid_input"
            ? "InvalidInput"
            : "ServerNotRunning";
        TryWriteAudit(operation, outcome, failureCategory, actor, guildId, channelId);
    }

    private static void TryWriteAudit(
        string operation,
        string outcome,
        string failureCategory,
        string actor,
        ulong? guildId,
        ulong? channelId)
    {
        try
        {
            OperationAuditLogger.TryLogOperationOutcome(
                operation,
                outcome,
                "discord_command",
                failureCategory,
                actor,
                guildId,
                channelId);
        }
        catch
        {
        }
    }
}
