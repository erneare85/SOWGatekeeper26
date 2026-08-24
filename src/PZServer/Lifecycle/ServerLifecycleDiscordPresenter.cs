using System;
using System.Threading.Tasks;

/// <summary>
/// Presents verified lifecycle results to Discord without letting auxiliary failures change outcomes.
/// </summary>
public sealed class ServerLifecycleDiscordPresenter
{
    private readonly Action<Exception, string> logTechnicalException;
    private readonly Action<string> logAuxiliaryFailure;

    /// <summary>
    /// Creates a presenter with production logging defaults or injectable collaborators for tests.
    /// </summary>
    public ServerLifecycleDiscordPresenter(
        Action<Exception, string> logTechnicalException = null,
        Action<string> logAuxiliaryFailure = null)
    {
        this.logTechnicalException = logTechnicalException
            ?? ((exception, context) => Logger.LogException(exception, context));
        this.logAuxiliaryFailure = logAuxiliaryFailure
            ?? (message => Logger.WriteLog(message));
    }

    /// <summary>
    /// Presents reactions and channel messages for a verified lifecycle result.
    /// </summary>
    public async Task PresentAsync(
        ServerLifecycleResult result,
        string operation,
        Func<Task> addSuccessReactionAsync,
        Func<Task> addFailureReactionAsync,
        Func<string, Task> sendChannelMessageAsync,
        string logContext)
    {
        if (result.TechnicalException != null)
        {
            ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                logTechnicalException,
                result.TechnicalException,
                "[PZServerCommand - " + logContext + "] Lifecycle operation failed.");
        }

        string messageKey = ServerLifecycleDiscordMessages.GetMessageKey(result, operation);
        bool sendChannelMessage = ShouldSendChannelMessage(result, operation);

        if (result.IsSuccess)
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                addSuccessReactionAsync,
                "[PZServerCommand - " + logContext + "] Success reaction failed.",
                logAuxiliaryFailure);
        }
        else
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                addFailureReactionAsync,
                "[PZServerCommand - " + logContext + "] Failure reaction failed.",
                logAuxiliaryFailure);
        }

        if (sendChannelMessage)
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => sendChannelMessageAsync(Localization.Get(messageKey)),
                "[PZServerCommand - " + logContext + "] Channel message failed.",
                logAuxiliaryFailure);
        }

        OperationAuditLogger.TryLogOperationOutcome(
            logContext,
            result.IsSuccess ? "succeeded" : "failed",
            "discord_command",
            result.IsSuccess ? null : result.Outcome.ToString());
    }

    /// <summary>
    /// Mirrors the existing Discord command contract for successful stop/save feedback.
    /// </summary>
    private static bool ShouldSendChannelMessage(ServerLifecycleResult result, string operation)
    {
        if (!result.IsSuccess)
            return true;

        return operation == "start" || operation == "restart";
    }
}
