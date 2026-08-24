using System.Collections.Generic;
using System.Threading.Tasks;

public static partial class Schedules
{
    private static readonly AutoServerStartScheduleFlow autoServerStartScheduleFlow = new AutoServerStartScheduleFlow();

    public static async Task AutoServerStart(List<object> args)
    {
        using (OperationCorrelationContext.BeginScope("schedule", "auto_server_start"))
        {
            var context = new AutoServerStartScheduleContext
            {
                IsAutoStartEnabled = () => Application.BotSettings.BotFeatureSettings.AutoServerStart,
                CanStartServer = ServerUtility.CanStartServer,
                StartAsync = () => ServerUtility.Lifecycle.StartAsync(),
                WriteLogAsync = () =>
                {
                    Logger.WriteLog("[AutoServerStart Schedule] Server is not running. Attempting to start the server.");
                    return Task.CompletedTask;
                },
                WriteLog = message => Logger.WriteLog(message),
                SendDiscordNotificationAsync = async () =>
                {
                    var logChannel = DiscordUtility.GetTextChannelById(Application.BotSettings.LogChannelId);
                    if (logChannel != null)
                        await logChannel.SendMessageAsync(Localization.Get("sch_autoserverstart_text"));
                },
                LogTechnicalException = (exception, contextMessage) => Logger.LogException(exception, contextMessage),
                LogAuxiliaryFailure = message => Logger.WriteLog(message)
            };

        #if !DEBUG
            ServerLifecycleResult result = ScheduleObservabilityHooks.AutoServerStartExecuteOverride != null
                ? await ScheduleObservabilityHooks.AutoServerStartExecuteOverride(context)
                : await autoServerStartScheduleFlow.ExecuteAsync(context);
            string outcome = result == null
                ? "skipped"
                : (result.IsSuccess ? "succeeded" : "failed");
            OperationAuditLogger.TryLogOperationOutcome(
                "auto_server_start",
                outcome,
                "schedule",
                result != null && !result.IsSuccess ? result.Outcome.ToString() : null);
        #endif
        }
    }
}
