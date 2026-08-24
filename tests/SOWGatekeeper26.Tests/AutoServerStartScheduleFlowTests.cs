using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

public class AutoServerStartScheduleFlowTests
{
    [Fact]
    public async Task ExecuteAsync_InvokesStart_WhenPreLogAndDiscordFail()
    {
        bool startInvoked = false;
        var flow = new AutoServerStartScheduleFlow();
        var context = new AutoServerStartScheduleContext
        {
            IsAutoStartEnabled = () => true,
            CanStartServer = () => true,
            StartAsync = () =>
            {
                startInvoked = true;
                return Task.FromResult(ServerLifecycleResult.Success());
            },
            WriteLogAsync = () => throw new InvalidOperationException("pre-log failed"),
            WriteLog = _ => throw new InvalidOperationException("post-log failed"),
            SendDiscordNotificationAsync = () => throw new InvalidOperationException("discord failed"),
            LogTechnicalException = (_, __) => { },
            LogAuxiliaryFailure = _ => { }
        };

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.True(startInvoked);
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task ExecuteAsync_PreservesFailedOutcome_WhenPostLoggingFails()
    {
        var flow = new AutoServerStartScheduleFlow();
        var context = new AutoServerStartScheduleContext
        {
            IsAutoStartEnabled = () => true,
            CanStartServer = () => true,
            StartAsync = () => Task.FromResult(new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed)),
            WriteLogAsync = () => Task.CompletedTask,
            WriteLog = _ => throw new InvalidOperationException("post-log failed"),
            SendDiscordNotificationAsync = () => Task.CompletedTask,
            LogTechnicalException = (_, __) => { },
            LogAuxiliaryFailure = _ => { }
        };

        ServerLifecycleResult result = await flow.ExecuteAsync(context);

        Assert.Equal(ServerLifecycleOutcome.StartFailed, result.Outcome);
    }
}

public class InitialAutoStartSupportTests
{
    [Fact]
    public async Task StartAndReportAsync_PreservesOutcome_WhenLoggingFails()
    {
        ServerLifecycleResult expected = new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed);

        ServerLifecycleResult result = await InitialAutoStartSupport.StartAndReportAsync(
            () => Task.FromResult(expected),
            _ => throw new InvalidOperationException("outcome log failed"),
            (_, __) => throw new InvalidOperationException("technical log failed"));

        Assert.Same(expected, result);
    }
}
