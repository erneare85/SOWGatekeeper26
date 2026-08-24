using System;
using System.Threading.Tasks;

/// <summary>
/// Presents verified backup results to Discord without letting auxiliary failures change outcomes.
/// </summary>
public sealed class ServerBackupDiscordPresenter
{
    private readonly Action<Exception, string> logTechnicalException;
    private readonly Action<string> logAuxiliaryFailure;

    /// <summary>
    /// Creates a presenter with production logging defaults or injectable collaborators for tests.
    /// </summary>
    public ServerBackupDiscordPresenter(
        Action<Exception, string> logTechnicalException = null,
        Action<string> logAuxiliaryFailure = null)
    {
        this.logTechnicalException = logTechnicalException
            ?? ((exception, context) => Logger.LogException(exception, context));
        this.logAuxiliaryFailure = logAuxiliaryFailure
            ?? (message => Logger.WriteLog(message));
    }

    /// <summary>
    /// Presents reactions and channel messages for a verified backup result.
    /// </summary>
    public async Task PresentAsync(
        ServerBackupResult result,
        Func<Task> addSuccessReactionAsync,
        Func<Task> addFailureReactionAsync,
        Func<string, Task> sendChannelMessageAsync,
        string actorLabel,
        ulong? guildId,
        ulong? channelId)
    {
        if (result.TechnicalException != null)
        {
            ServerLifecycleAuxiliarySupport.TryLogTechnicalException(
                logTechnicalException,
                result.TechnicalException,
                "[BotCommands - backup_server] Backup operation failed.");
        }

        string messageKey = ServerBackupDiscordMessages.GetMessageKey(result);
        string message = BuildMessage(result, messageKey);

        if (result.IsSuccess)
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                addSuccessReactionAsync,
                "[BotCommands - backup_server] Success reaction failed.",
                logAuxiliaryFailure);
        }
        else
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                addFailureReactionAsync,
                "[BotCommands - backup_server] Failure reaction failed.",
                logAuxiliaryFailure);
        }

        await ServerLifecycleAuxiliarySupport.TryRunAsync(
            () => sendChannelMessageAsync(message),
            "[BotCommands - backup_server] Channel message failed.",
            logAuxiliaryFailure);

        OperationAuditLogger.TryLogOperationOutcome(
            "backup_server",
            result.IsSuccess ? "succeeded" : "failed",
            "discord_command",
            result.IsSuccess ? null : result.Outcome.ToString(),
            actorLabel,
            guildId,
            channelId,
            result.IsSuccess ? result.PublishedEntryCount : (int?)null);
    }

    private static string BuildMessage(ServerBackupResult result, string messageKey)
    {
        if (result.IsSuccess)
        {
            if (messageKey == "disc_cmd_backup_server_finish_warning")
            {
                return Localization.Get(messageKey).KeyFormat(
                    ("snapshot_name", result.PublishedSnapshotName ?? "snapshot"),
                    ("entry_count", result.PublishedEntryCount));
            }

            return Localization.Get(messageKey).KeyFormat(
                ("snapshot_name", result.PublishedSnapshotName ?? "snapshot"),
                ("entry_count", result.PublishedEntryCount));
        }

        return Localization.Get(messageKey);
    }
}
