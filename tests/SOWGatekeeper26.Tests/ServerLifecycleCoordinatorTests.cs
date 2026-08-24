using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Settings;
using Xunit;

public class ServerLifecycleCoordinatorTests : IDisposable
{
    private readonly BotSettings originalSettings;

    public ServerLifecycleCoordinatorTests()
    {
        originalSettings = Application.BotSettings;
        Application.BotSettings = new BotSettings
        {
            ServerLifecycleSettings = new Settings.ServerLifecycleSettings
            {
                GracefulStopTimeoutSeconds = 5,
                StartConfirmationSeconds = 1,
                EnableForceKillOnStopTimeout = false
            }
        };
    }

    public void Dispose()
    {
        Application.BotSettings = originalSettings;
    }

    [Fact]
    public async Task StartAsync_Succeeds_WithMinimalConfirmation()
    {
        var factory = new FakeServerProcessFactory();
        var delay = new FakeProcessDelay();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, delay);

        ServerLifecycleResult result = await coordinator.StartAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(ServerLifecycleOutcome.Succeeded, result.Outcome);
        Assert.True(coordinator.IsServerRunning());
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task StartAsync_ReturnsAlreadyStarted_WhenInstanceIsAlive()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());

        await coordinator.StartAsync();
        ServerLifecycleResult second = await coordinator.StartAsync();

        Assert.Equal(ServerLifecycleOutcome.AlreadyStarted, second.Outcome);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task StartAsync_ConcurrentCalls_CreateAtMostOneProcess()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());

        Task<ServerLifecycleResult> first = coordinator.StartAsync();
        Task<ServerLifecycleResult> second = coordinator.StartAsync();
        ServerLifecycleResult[] results = await Task.WhenAll(first, second);

        Assert.Single(factory.Created);
        Assert.Contains(results, r => r.Outcome == ServerLifecycleOutcome.Succeeded);
        Assert.Contains(results, r => r.Outcome == ServerLifecycleOutcome.AlreadyStarted);
    }

    [Fact]
    public async Task StopAsync_SendsSaveQuit_AndConfirmsExit()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.WaitReturnsExited = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "save", "quit" }, process.Lines);
        Assert.False(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StopAsync_ReturnsStopTimeout_WhenProcessIgnoresQuit()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = false;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].IgnoreQuit = true;
        factory.Created[0].WaitReturnsExited = false;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.StopTimeout, result.Outcome);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StopAsync_WithTimeoutWithoutForceKill_KeepsInstanceAliveAndBlocksAnotherStart()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = false;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].IgnoreQuit = true;
        factory.Created[0].WaitReturnsExited = false;

        await coordinator.StopAsync();
        ServerLifecycleResult startResult = await coordinator.StartAsync();

        Assert.Equal(ServerLifecycleOutcome.AlreadyStarted, startResult.Outcome);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task StopAsync_WithForceKillEnabled_ReturnsForceKillSucceeded()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.IgnoreQuit = true;
        process.WaitReturnsExited = false;
        process.ExitOnKill = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.ForceKillSucceeded, result.Outcome);
        Assert.True(process.KillCalled);
        Assert.False(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StopAsync_WithForceKillFailure_ReturnsForceKillFailed()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.IgnoreQuit = true;
        process.WaitReturnsExited = false;
        process.FailKill = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.ForceKillFailed, result.Outcome);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task RestartAsync_DoesNotStartReplacement_UntilPreviousInstanceExits()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle first = factory.Created[0];

        first.IgnoreQuit = true;
        first.WaitReturnsExited = false;
        ServerLifecycleResult restartResult = await coordinator.RestartAsync();

        Assert.Equal(ServerLifecycleOutcome.StopTimeout, restartResult.Outcome);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task RestartAsync_FailsWithoutReplacement_WhenPreviousDoesNotTerminate()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].IgnoreQuit = true;
        factory.Created[0].WaitReturnsExited = false;

        ServerLifecycleResult result = await coordinator.RestartAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(ServerLifecycleOutcome.StopTimeout, result.Outcome);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task RestartAsync_Succeeds_WhenNewInstanceRemainsAliveDuringConfirmation()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].WaitReturnsExited = true;

        ServerLifecycleResult result = await coordinator.RestartAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(2, factory.Created.Count);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StartAsync_ReturnsProcessExitedDuringConfirmation_WhenInstanceDiesEarly()
    {
        var factory = new FakeServerProcessFactory();
        var delay = new FakeProcessDelay();
        FakeServerProcessHandle dyingProcess = new FakeServerProcessHandle();
        factory.NextProcess = dyingProcess;
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, delay);
        delay.OnDelay = () =>
        {
            dyingProcess.HasExited = true;
            return Task.CompletedTask;
        };

        ServerLifecycleResult result = await coordinator.StartAsync();

        Assert.Equal(ServerLifecycleOutcome.ProcessExitedDuringConfirmation, result.Outcome);
        Assert.False(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task SaveAsync_ReturnsStdinCommandFailed_WhenWriteFails()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].FailWrite = true;

        ServerLifecycleResult result = await coordinator.SaveAsync();

        Assert.Equal(ServerLifecycleOutcome.StdinCommandFailed, result.Outcome);
    }

    [Fact]
    public async Task StopAsync_ReturnsStdinCommandFailed_WhenQuitWriteFails()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.FailWriteOnCommand = "quit";

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.StdinCommandFailed, result.Outcome);
        Assert.Contains("save", process.Lines);
    }

    [Fact]
    public async Task ConcurrentStopAndRestart_AreSerialized()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].WaitReturnsExited = true;

        Task<ServerLifecycleResult> stopTask = coordinator.StopAsync();
        Task<ServerLifecycleResult> restartTask = coordinator.RestartAsync();
        await Task.WhenAll(stopTask, restartTask);

        ServerLifecycleResult stopResult = await stopTask;
        ServerLifecycleResult restartResult = await restartTask;

        Assert.True(stopResult.IsSuccess || restartResult.Outcome == ServerLifecycleOutcome.AlreadyStopped);
    }

    [Fact]
    public void DiscordMessages_MapFailureWithoutSuccessKeyForStopTimeout()
    {
        var result = new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout);
        string key = ServerLifecycleDiscordMessages.GetMessageKey(result, "stop");
        Assert.Equal("disc_cmd_lifecycle_stop_timeout", key);
    }

    [Fact]
    public void DiscordMessages_MapSuccessForVerifiedRestart()
    {
        string key = ServerLifecycleDiscordMessages.GetMessageKey(ServerLifecycleResult.Success(), "restart");
        Assert.Equal("disc_cmd_restart_server_ok", key);
    }

    [Fact]
    public void DiscordMessages_MapRestartAfterForceKill()
    {
        string key = ServerLifecycleDiscordMessages.GetMessageKey(
            ServerLifecycleResult.RestartAfterForceKill(),
            "restart");
        Assert.Equal("disc_cmd_restart_server_ok_force_kill", key);
    }

    [Fact]
    public async Task StartAsync_PreservesSuccess_WhenRegisterProcessThrows()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(
            factory,
            new FakeProcessDelay(),
            registerProcess: _ => { throw new IOException("register failed"); });

        ServerLifecycleResult result = await coordinator.StartAsync();

        Assert.True(result.IsSuccess);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StartAsync_PreservesSuccess_WhenOnStartConfirmedThrows()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(
            factory,
            new FakeProcessDelay(),
            onStartConfirmed: () => { throw new IOException("scheduler reset failed"); });

        ServerLifecycleResult result = await coordinator.StartAsync();

        Assert.True(result.IsSuccess);
        Assert.True(coordinator.IsServerRunning());
        ServerLifecycleResult secondStart = await coordinator.StartAsync();
        Assert.Equal(ServerLifecycleOutcome.AlreadyStarted, secondStart.Outcome);
    }

    [Fact]
    public async Task StopAsync_PreservesSuccess_WhenClearRegisteredProcessThrows()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(
            factory,
            new FakeProcessDelay(),
            clearRegisteredProcess: () => { throw new IOException("clear failed"); });
        await coordinator.StartAsync();
        factory.Created[0].WaitReturnsExited = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.True(result.IsSuccess);
        Assert.False(coordinator.IsServerRunning());
        Assert.True((await coordinator.StartAsync()).IsSuccess);
    }

    [Fact]
    public async Task StopAsync_ReturnsSuccess_WhenWaitTimesOutButCapturedInstanceAlreadyExited()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].ExitOnWaitTimeout = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.True(result.IsSuccess);
        Assert.False(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task StopAsync_WithForceKillEnabled_DoesNotKill_WhenInstanceAlreadyExitedAtBoundary()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.ExitOnWaitTimeout = true;

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.True(result.IsSuccess);
        Assert.False(process.KillCalled);
    }

    [Fact]
    public async Task StopAsync_ReturnsOperationCancelled_WhenWaitIsCancelled()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.IgnoreQuit = true;
        process.WaitReturnsExited = false;
        using var cancellation = new CancellationTokenSource();
        process.CancelOnWaitSource = cancellation;

        ServerLifecycleResult result = await coordinator.StopAsync(cancellation.Token);

        Assert.Equal(ServerLifecycleOutcome.OperationCancelled, result.Outcome);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task RestartAsync_ReturnsRestartSucceededAfterForceKill_WhenReplacementIsConfirmed()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle first = factory.Created[0];
        first.IgnoreQuit = true;
        first.WaitReturnsExited = false;
        first.ExitOnKill = true;

        ServerLifecycleResult result = await coordinator.RestartAsync();

        Assert.Equal(ServerLifecycleOutcome.RestartSucceededAfterForceKill, result.Outcome);
        Assert.True(result.IsSuccess);
        Assert.Equal(2, factory.Created.Count);
        Assert.True(coordinator.IsServerRunning());
    }

    [Fact]
    public async Task RestartAsync_ReturnsStartFailure_WhenForceKillSucceedsButReplacementDiesEarly()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        var delay = new FakeProcessDelay();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, delay);
        await coordinator.StartAsync();
        FakeServerProcessHandle first = factory.Created[0];
        first.IgnoreQuit = true;
        first.WaitReturnsExited = false;
        first.ExitOnKill = true;
        FakeServerProcessHandle secondProcess = new FakeServerProcessHandle();
        factory.NextProcess = secondProcess;
        delay.OnDelay = () =>
        {
            secondProcess.HasExited = true;
            return Task.CompletedTask;
        };

        ServerLifecycleResult result = await coordinator.RestartAsync();

        Assert.Equal(ServerLifecycleOutcome.ProcessExitedDuringConfirmation, result.Outcome);
        Assert.False(result.IsSuccess);
        Assert.NotNull(result.RestartMetadata);
        Assert.Equal(ServerLifecycleStopPhase.ForceKill, result.RestartMetadata.PreviousStopPhase);
        Assert.True(result.RestartMetadata.PreviousInstanceTerminated);
        Assert.True(result.RestartMetadata.ReplacementAttempted);
    }

    [Fact]
    public async Task RestartAsync_PreservesForceKillMetadata_WhenReplacementStartFails()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory { FailAfterFirstStart = true };
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle first = factory.Created[0];
        first.IgnoreQuit = true;
        first.WaitReturnsExited = false;
        first.ExitOnKill = true;

        ServerLifecycleResult result = await coordinator.RestartAsync();

        Assert.Equal(ServerLifecycleOutcome.StartFailed, result.Outcome);
        Assert.False(result.IsSuccess);
        Assert.Equal(ServerLifecycleStopPhase.ForceKill, result.RestartMetadata.PreviousStopPhase);
        Assert.True(result.RestartMetadata.PreviousInstanceTerminated);
        Assert.True(result.RestartMetadata.ReplacementAttempted);
    }

    [Fact]
    public async Task StopAsync_ReturnsUnexpectedFailure_WhenWaitThrowsTechnicalFault()
    {
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        factory.Created[0].ThrowOnWait = new InvalidOperationException("wait api failed");

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.UnexpectedFailure, result.Outcome);
        Assert.NotNull(result.TechnicalException);
    }

    [Fact]
    public async Task StartAsync_ReturnsOperationCancelled_WhenCancelledBeforeLockIsAcquired()
    {
        var factory = new FakeServerProcessFactory();
        var delay = new FakeProcessDelay { HoldConfirmation = new System.Threading.Tasks.TaskCompletionSource<bool>() };
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, delay);
        System.Threading.Tasks.Task<ServerLifecycleResult> holder = coordinator.StartAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ServerLifecycleResult cancelled = await coordinator.StartAsync(cancellation.Token);

        Assert.Equal(ServerLifecycleOutcome.OperationCancelled, cancelled.Outcome);
        Assert.Single(factory.Created);
        delay.HoldConfirmation.SetResult(true);
        Assert.True((await holder).IsSuccess);
        Assert.True((await coordinator.SaveAsync()).IsSuccess);
    }

    [Fact]
    public async Task StopAsync_WithForceKillEnabled_PreservesTechnicalException_WhenPostKillWaitFails()
    {
        Application.BotSettings.ServerLifecycleSettings.EnableForceKillOnStopTimeout = true;
        var factory = new FakeServerProcessFactory();
        ServerLifecycleCoordinator coordinator = CreateCoordinator(factory, new FakeProcessDelay());
        await coordinator.StartAsync();
        FakeServerProcessHandle process = factory.Created[0];
        process.IgnoreQuit = true;
        process.WaitReturnsExited = false;
        process.ExitOnKill = true;
        process.ThrowOnWaitAfterKill = new InvalidOperationException("post-kill wait failed");

        ServerLifecycleResult result = await coordinator.StopAsync();

        Assert.Equal(ServerLifecycleOutcome.ForceKillFailed, result.Outcome);
        Assert.False(result.IsSuccess);
        Assert.NotNull(result.TechnicalException);
        Assert.IsType<InvalidOperationException>(result.TechnicalException);
        Assert.True(process.KillCalled);
    }

    [Fact]
    public async Task SaveAsync_ReturnsOperationCancelled_WhenCancelledBeforeLockIsAcquired()
    {
        var delay = new FakeProcessDelay { HoldConfirmation = new System.Threading.Tasks.TaskCompletionSource<bool>() };
        ServerLifecycleCoordinator coordinator = CreateCoordinator(new FakeServerProcessFactory(), delay);
        System.Threading.Tasks.Task<ServerLifecycleResult> holder = coordinator.StartAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ServerLifecycleResult cancelled = await coordinator.SaveAsync(cancellation.Token);

        Assert.Equal(ServerLifecycleOutcome.OperationCancelled, cancelled.Outcome);
        delay.HoldConfirmation.SetResult(true);
        await holder;
    }

    [Fact]
    public async Task RestartAsync_ReturnsOperationCancelled_WhenCancelledBeforeLockIsAcquired()
    {
        var delay = new FakeProcessDelay { HoldConfirmation = new System.Threading.Tasks.TaskCompletionSource<bool>() };
        ServerLifecycleCoordinator coordinator = CreateCoordinator(new FakeServerProcessFactory(), delay);
        System.Threading.Tasks.Task<ServerLifecycleResult> holder = coordinator.StartAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ServerLifecycleResult cancelled = await coordinator.RestartAsync(cancellation.Token);

        Assert.Equal(ServerLifecycleOutcome.OperationCancelled, cancelled.Outcome);
        delay.HoldConfirmation.SetResult(true);
        await holder;
    }

    [Fact]
    public async Task StopAsync_ReturnsOperationCancelled_WhenCancelledBeforeLockIsAcquired()
    {
        var delay = new FakeProcessDelay { HoldConfirmation = new System.Threading.Tasks.TaskCompletionSource<bool>() };
        ServerLifecycleCoordinator coordinator = CreateCoordinator(new FakeServerProcessFactory(), delay);
        System.Threading.Tasks.Task<ServerLifecycleResult> holder = coordinator.StartAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ServerLifecycleResult cancelled = await coordinator.StopAsync(cancellation.Token);

        Assert.Equal(ServerLifecycleOutcome.OperationCancelled, cancelled.Outcome);
        delay.HoldConfirmation.SetResult(true);
        await holder;
    }

  private static ServerLifecycleCoordinator CreateCoordinator(
        FakeServerProcessFactory factory,
        FakeProcessDelay delay,
        bool backupRunning = false,
        Action onStartConfirmed = null,
        Action<IServerProcessHandle> registerProcess = null,
        Action clearRegisteredProcess = null)
    {
        return new ServerLifecycleCoordinator(
            factory,
            delay,
            () => backupRunning,
            onStartConfirmed ?? (() => { }),
            registerProcess ?? (_ => { }),
            clearRegisteredProcess ?? (() => { }),
            new ServerBackupLifecycleGate());
    }

    private sealed class FakeServerProcessFactory : IServerProcessFactory
    {
        public List<FakeServerProcessHandle> Created { get; } = new List<FakeServerProcessHandle>();

        public FakeServerProcessHandle NextProcess { get; set; }

        public bool FailAfterFirstStart { get; set; }

        public IServerProcessHandle Start(string serverBatchPath)
        {
            if (FailAfterFirstStart && Created.Count >= 1)
                throw new InvalidOperationException("Simulated replacement start failure.");

            FakeServerProcessHandle process = NextProcess ?? new FakeServerProcessHandle();
            Created.Add(process);
            return process;
        }
    }

    private sealed class FakeProcessDelay : IProcessDelay
    {
        public Func<Task> OnDelay { get; set; }

        public System.Threading.Tasks.TaskCompletionSource<bool> HoldConfirmation { get; set; }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (HoldConfirmation != null)
                return HoldConfirmation.Task;

            if (OnDelay != null)
                return OnDelay();

            return Task.CompletedTask;
        }
    }

    private sealed class FakeServerProcessHandle : IServerProcessHandle
    {
        public bool HasExited { get; set; }

        public bool IgnoreQuit { get; set; }

        public bool FailWrite { get; set; }

        public string FailWriteOnCommand { get; set; }

        public bool FailKill { get; set; }

        public bool ExitOnQuit { get; set; } = true;

        public bool ExitOnKill { get; set; }

        public bool WaitReturnsExited { get; set; } = true;

        public bool ExitOnWaitTimeout { get; set; }

        public Exception ThrowOnWait { get; set; }

        public Exception ThrowOnWaitAfterKill { get; set; }

        public bool KillCalled { get; private set; }

        public List<string> Lines { get; } = new List<string>();

        public void WriteLine(string line)
        {
            if (FailWrite || FailWriteOnCommand == line)
                throw new IOException("Simulated stdin write failure.");

            Lines.Add(line);
            if (line == "quit" && ExitOnQuit && !IgnoreQuit)
                HasExited = true;
        }

        public void Flush()
        {
            if (FailWrite)
                throw new IOException("Simulated stdin flush failure.");
        }

        public void Kill(bool entireProcessTree)
        {
            KillCalled = true;
            if (FailKill)
                throw new InvalidOperationException("Simulated kill failure.");

            if (ExitOnKill)
                HasExited = true;
        }

        public CancellationTokenSource CancelOnWaitSource { get; set; }

        public Task<ProcessExitWaitResult> WaitForExitAsync(int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            if (ThrowOnWait != null)
                throw ThrowOnWait;

            if (ThrowOnWaitAfterKill != null && KillCalled)
                throw ThrowOnWaitAfterKill;

            CancelOnWaitSource?.Cancel();

            if (cancellationToken.IsCancellationRequested)
                return Task.FromResult(ProcessExitWaitResult.Cancelled);

            if (HasExited)
                return Task.FromResult(ProcessExitWaitResult.Exited);

            if (ExitOnWaitTimeout)
            {
                HasExited = true;
                return Task.FromResult(ProcessExitWaitResult.TimedOut);
            }

            if (WaitReturnsExited && !IgnoreQuit)
            {
                HasExited = true;
                return Task.FromResult(ProcessExitWaitResult.Exited);
            }

            return Task.FromResult(ProcessExitWaitResult.TimedOut);
        }
    }
}
