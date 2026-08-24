using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public class ServerRestartScheduleFlowTests
{
    [Fact]
    public async Task ExecuteAsync_WaitsForRestartResult_AndRestoresIntervalOnSuccess()
    {
        var flow = new ServerRestartScheduleFlow();
        (ServerRestartScheduleContext context, List<string> actions, List<string> messages) = CreateContext(
            restartAsync: () => Task.FromResult(ServerLifecycleResult.Success()));

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.True(result.IsSuccess);
        Assert.Contains("suspend", actions);
        Assert.Contains("restore", actions);
        Assert.Contains(actions, action => action.Contains("Restart outcome: Succeeded"));
        Assert.Contains("sch_serverrestart_result_ok", messages);
    }

    [Fact]
    public async Task ExecuteAsync_RestoresInterval_WhenRestartTimesOut()
    {
        var flow = new ServerRestartScheduleFlow();
        (ServerRestartScheduleContext context, List<string> actions, List<string> messages) = CreateContext(
            restartAsync: () => Task.FromResult(new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout)));

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.Equal(ServerLifecycleOutcome.StopTimeout, result.Outcome);
        Assert.Contains("restore", actions);
        Assert.Contains("sch_serverrestart_result_fail", messages);
    }

    [Fact]
    public async Task ExecuteAsync_RestoresInterval_WhenLoggingAndDiscordFail()
    {
        var flow = new ServerRestartScheduleFlow();
        (ServerRestartScheduleContext context, List<string> actions, List<string> _) = CreateContext(
            restartAsync: () => Task.FromResult(new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed)),
            failDiscord: true,
            failLogging: true);

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.Equal(ServerLifecycleOutcome.StartFailed, result.Outcome);
        Assert.Contains("restore", actions);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsForceKillRestartOutcome_WithoutLosingScheduleRearm()
    {
        var flow = new ServerRestartScheduleFlow();
        (ServerRestartScheduleContext context, List<string> actions, List<string> messages) = CreateContext(
            restartAsync: () => Task.FromResult(ServerLifecycleResult.RestartAfterForceKill()));

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.Equal(ServerLifecycleOutcome.RestartSucceededAfterForceKill, result.Outcome);
        Assert.Contains("sch_serverrestart_result_ok_force_kill", messages);
        Assert.Contains("restore", actions);
    }

    [Fact]
    public async Task ExecuteAsync_ReportsForceKillReplacementFailure_InScheduleLogAndMessage()
    {
        var flow = new ServerRestartScheduleFlow();
        (ServerRestartScheduleContext context, List<string> actions, List<string> messages) = CreateContext(
            restartAsync: () => Task.FromResult(ServerLifecycleResult.FailedReplacementAfterStop(
                ServerLifecycleOutcome.StartFailed,
                ServerLifecycleStopPhase.ForceKill,
                new InvalidOperationException("technical"))));

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.Equal(ServerLifecycleOutcome.StartFailed, result.Outcome);
        Assert.Contains(actions, action => action.Contains("previous stop: ForceKill"));
        Assert.Contains("sch_serverrestart_result_fail_after_force_kill", messages);
        Assert.Contains("restore", actions);
    }

    [Fact]
    public void GetResultMessageKey_DistinguishesGracefulAndForceKillRestart()
    {
        Assert.Equal(
            "sch_serverrestart_result_ok",
            ServerRestartScheduleMessages.GetResultMessageKey(ServerLifecycleResult.Success()));
        Assert.Equal(
            "sch_serverrestart_result_ok_force_kill",
            ServerRestartScheduleMessages.GetResultMessageKey(ServerLifecycleResult.RestartAfterForceKill()));
        Assert.Equal(
            "sch_serverrestart_result_fail",
            ServerRestartScheduleMessages.GetResultMessageKey(new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout)));
        Assert.Equal(
            "sch_serverrestart_result_fail_after_force_kill",
            ServerRestartScheduleMessages.GetResultMessageKey(
                ServerLifecycleResult.FailedReplacementAfterStop(
                    ServerLifecycleOutcome.ProcessExitedDuringConfirmation,
                    ServerLifecycleStopPhase.ForceKill)));
    }

    private static (ServerRestartScheduleContext context, List<string> actions, List<string> messages) CreateContext(
        Func<Task<ServerLifecycleResult>> restartAsync,
        bool failDiscord = false,
        bool failLogging = false)
    {
        List<string> actions = new List<string>();
        List<string> messages = new List<string>();

        var context = new ServerRestartScheduleContext
        {
            IsServerRunning = () => true,
            RestartAsync = restartAsync,
            SuspendInterval = () => actions.Add("suspend"),
            RestoreInterval = () => actions.Add("restore"),
            Localize = key => key,
            SendLogChannelMessageAsync = message =>
            {
                if (failDiscord)
                    throw new InvalidOperationException("discord failed");

                messages.Add(message);
                return Task.CompletedTask;
            },
            SendPublicChannelMessageAsync = _ => Task.CompletedTask,
            WriteLog = message =>
            {
                if (failLogging)
                    throw new IOException("log failed");

                actions.Add(message);
            },
            LogTechnicalException = (exception, contextMessage) =>
            {
                if (failLogging)
                    throw new IOException("technical log failed");
            },
            LogAuxiliaryFailure = _ => { }
        };

        return (context, actions, messages);
    }
}
