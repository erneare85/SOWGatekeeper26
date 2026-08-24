/// <summary>
/// Localization keys for backup Discord feedback mapped from typed backup outcomes.
/// </summary>
public static class ServerBackupDiscordMessages
{
    /// <summary>
    /// Resolves the safe Discord message key for a backup result.
    /// </summary>
    public static string GetMessageKey(ServerBackupResult result)
    {
        switch (result.Outcome)
        {
            case ServerBackupOutcome.Succeeded:
                return string.IsNullOrWhiteSpace(result.WarningMessage)
                    ? "disc_cmd_backup_server_finish"
                    : "disc_cmd_backup_server_finish_warning";
            case ServerBackupOutcome.AlreadyRunning:
                return "disc_cmd_backup_server_warn_already_running";
            case ServerBackupOutcome.ServerRunning:
                return "disc_cmd_backup_server_warn";
            case ServerBackupOutcome.Cancelled:
                return "disc_cmd_backup_server_warn_cancelled";
            case ServerBackupOutcome.SourceMissing:
                return "disc_cmd_backup_server_warn_source_missing";
            case ServerBackupOutcome.ValidationFailed:
            case ServerBackupOutcome.CreationFailed:
            case ServerBackupOutcome.PublishFailed:
            case ServerBackupOutcome.UnexpectedFailure:
            default:
                return "disc_cmd_backup_server_warn_failed";
        }
    }
}
