using System.Collections.Generic;
using System.Threading.Tasks;

public static partial class Schedules
{
    private static readonly ServerRestartScheduleFlow serverRestartScheduleFlow = new ServerRestartScheduleFlow();

    public static async Task ServerRestart(List<object> args)
    {
        using (OperationCorrelationContext.BeginScope("schedule", "server_restart"))
        {
            if(Application.BotSettings.ServerScheduleSettings.ServerRestartScheduleType.ToLower() == "time"
            && ServerUtility.AbortNextTimedServerRestart)
            {
                ServerUtility.AbortNextTimedServerRestart = false;
                ServerUtility.ResetServerRestartInterval();
                OperationAuditLogger.TryLogOperationOutcome("server_restart", "skipped", "schedule");
                return;
            }

            var logChannel = DiscordUtility.GetTextChannelById(Application.BotSettings.LogChannelId);
            var publicChannel = DiscordUtility.GetTextChannelById(Application.BotSettings.PublicChannelId);

            var context = new ServerRestartScheduleContext
            {
                IsServerRunning = ServerUtility.IsServerRunning,
                RestartAsync = () => ServerUtility.Lifecycle.RestartAsync(),
                SuspendInterval = () => Scheduler.GetItem("ServerRestart")?.UpdateInterval(999999999),
                RestoreInterval = ServerUtility.ResetServerRestartInterval,
                Localize = key => Localization.Get(key),
                SendLogChannelMessageAsync = message => logChannel != null
                    ? logChannel.SendMessageAsync(message)
                    : Task.CompletedTask,
                SendPublicChannelMessageAsync = message => publicChannel != null
                    ? publicChannel.SendMessageAsync(message)
                    : Task.CompletedTask,
                WriteLog = message => Logger.WriteLog(message),
                LogTechnicalException = (exception, contextMessage) => Logger.LogException(exception, contextMessage),
                LogAuxiliaryFailure = message => Logger.WriteLog(message)
            };

            ServerLifecycleResult result = ScheduleObservabilityHooks.ServerRestartExecuteOverride != null
                ? await ScheduleObservabilityHooks.ServerRestartExecuteOverride(context)
                : await serverRestartScheduleFlow.ExecuteAsync(context);
            string outcome = result == null
                ? "skipped"
                : (result.IsSuccess ? "succeeded" : "failed");
            OperationAuditLogger.TryLogOperationOutcome(
                "server_restart",
                outcome,
                "schedule",
                result != null && !result.IsSuccess ? result.Outcome.ToString() : null);
        }
    }
}
