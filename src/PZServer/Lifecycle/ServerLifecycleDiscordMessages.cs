/// <summary>
/// Maps lifecycle results to safe Discord localization keys.
/// </summary>
public static class ServerLifecycleDiscordMessages
{
    /// <summary>
    /// Returns a localization key for user-facing feedback about a lifecycle result.
    /// </summary>
    public static string GetMessageKey(ServerLifecycleResult result, string operation)
    {
        if (operation == "restart"
            && !result.IsSuccess
            && result.RestartMetadata != null
            && result.RestartMetadata.PreviousStopPhase == ServerLifecycleStopPhase.ForceKill
            && result.RestartMetadata.ReplacementAttempted)
        {
            return "disc_cmd_restart_server_fail_after_force_kill";
        }

        switch (result.Outcome)
        {
            case ServerLifecycleOutcome.Succeeded:
                return GetSuccessKey(operation);
            case ServerLifecycleOutcome.AlreadyStarted:
                return "disc_cmd_start_server_warn_running";
            case ServerLifecycleOutcome.AlreadyStopped:
                return "disc_cmd_lifecycle_already_stopped";
            case ServerLifecycleOutcome.BlockedByBackup:
                return "disc_cmd_start_server_warn_backup";
            case ServerLifecycleOutcome.StdinCommandFailed:
                return "disc_cmd_lifecycle_stdin_failed";
            case ServerLifecycleOutcome.StopTimeout:
                return "disc_cmd_lifecycle_stop_timeout";
            case ServerLifecycleOutcome.ForceKillSucceeded:
                return "disc_cmd_lifecycle_stop_force_kill_ok";
            case ServerLifecycleOutcome.ForceKillFailed:
                return "disc_cmd_lifecycle_stop_force_kill_failed";
            case ServerLifecycleOutcome.StartFailed:
                return "disc_cmd_lifecycle_start_failed";
            case ServerLifecycleOutcome.ProcessExitedDuringConfirmation:
                return "disc_cmd_lifecycle_start_exit_early";
            case ServerLifecycleOutcome.OperationCancelled:
                return "disc_cmd_lifecycle_operation_cancelled";
            case ServerLifecycleOutcome.RestartSucceededAfterForceKill:
                return "disc_cmd_restart_server_ok_force_kill";
            default:
                return "disc_cmd_lifecycle_unexpected_failure";
        }
    }

    private static string GetSuccessKey(string operation)
    {
        switch (operation)
        {
            case "start":
                return "disc_cmd_start_server_ok";
            case "stop":
                return "disc_cmd_lifecycle_stop_ok";
            case "save":
                return "disc_cmd_lifecycle_save_ok";
            case "restart":
                return "disc_cmd_restart_server_ok";
            default:
                return "disc_cmd_lifecycle_operation_ok";
        }
    }
}
