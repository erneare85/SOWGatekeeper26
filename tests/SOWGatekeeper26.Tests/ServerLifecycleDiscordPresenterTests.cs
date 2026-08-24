using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

public class ServerLifecycleDiscordPresenterTests
{
    [Fact]
    public async Task PresentAsync_AttemptsReactionAndMessage_OnSuccessfulRestart_WhenLoggerFails()
    {
        bool loggerInvoked = false;
        var presenter = new ServerLifecycleDiscordPresenter(
            (exception, context) =>
            {
                loggerInvoked = true;
                throw new InvalidOperationException("logger failed");
            },
            _ => { });

        List<string> steps = new List<string>();
        var result = new ServerLifecycleResult(
            ServerLifecycleOutcome.StartFailed,
            new InvalidOperationException("technical failure"));

        await presenter.PresentAsync(
            result,
            "restart",
            () => { steps.Add("success-reaction"); return Task.CompletedTask; },
            () => { steps.Add("failure-reaction"); return Task.CompletedTask; },
            message => { steps.Add("message:" + message); return Task.CompletedTask; },
            "restart_server");

        Assert.True(loggerInvoked);
        Assert.Contains("failure-reaction", steps);
        Assert.Contains("message:" + Localization.Get("disc_cmd_lifecycle_start_failed"), steps);
    }

    [Fact]
    public async Task PresentAsync_AttemptsChannelMessage_WhenFailureReactionThrows()
    {
        var presenter = new ServerLifecycleDiscordPresenter();
        List<string> steps = new List<string>();
        var result = new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout);

        await presenter.PresentAsync(
            result,
            "stop",
            () => Task.CompletedTask,
            () => throw new InvalidOperationException("reaction failed"),
            message => { steps.Add("message:" + message); return Task.CompletedTask; },
            "stop_server");

        Assert.Contains("message:" + Localization.Get("disc_cmd_lifecycle_stop_timeout"), steps);
    }

    [Fact]
    public async Task PresentAsync_UsesForceKillRestartMessage_WhenOutcomeRequiresIt()
    {
        var presenter = new ServerLifecycleDiscordPresenter();
        string sentMessage = null;

        await presenter.PresentAsync(
            ServerLifecycleResult.RestartAfterForceKill(),
            "restart",
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            message => { sentMessage = message; return Task.CompletedTask; },
            "restart_server");

        Assert.Equal(Localization.Get("disc_cmd_restart_server_ok_force_kill"), sentMessage);
    }

    [Fact]
    public async Task PresentAsync_DoesNotThrow_WhenMessageSendFailsOnFailureOutcome()
    {
        var presenter = new ServerLifecycleDiscordPresenter();
        var result = new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed);

        await presenter.PresentAsync(
            result,
            "start",
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            _ => throw new InvalidOperationException("message failed"),
            "start_server");
    }
}
