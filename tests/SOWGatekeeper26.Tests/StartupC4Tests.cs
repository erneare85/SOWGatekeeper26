using System;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;
using Xunit;

public class StartupC4Tests
{
    [Fact]
    public async Task ProductionReadyWaiter_SequentialCycles_BothCompleteReady()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        DiscordSocketClient clientA = new DiscordSocketClient();
        DiscordSocketClient clientB = new DiscordSocketClient();

        waiter.Register(clientA);
        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult resultA = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        waiter.Register(clientB);
        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult resultB = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.Ready, resultA.Outcome);
        Assert.Equal(DiscordReadyWaitOutcome.Ready, resultB.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_RegisterDuringActiveWait_IsRejectedAndFirstCompletesReady()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        DiscordSocketClient clientA = new DiscordSocketClient();
        DiscordSocketClient clientB = new DiscordSocketClient();
        waiter.Register(clientA);

        Task<DiscordReadyWaitResult> waitA = Task.Run(async () =>
            await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(2), CancellationToken.None));

        await Task.Delay(50);
        Assert.Throws<InvalidOperationException>(() => waiter.Register(clientB));

        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult resultA = await waitA;

        Assert.Equal(DiscordReadyWaitOutcome.Ready, resultA.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_ConcurrentWaits_SecondFailsWithoutAffectingFirst()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());

        Task<DiscordReadyWaitResult> firstWait = Task.Run(async () =>
            await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(2), CancellationToken.None));
        await Task.Delay(50);

        DiscordReadyWaitResult secondResult = await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal(DiscordReadyWaitOutcome.TechnicalFailure, secondResult.Outcome);

        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult firstResult = await firstWait;

        Assert.Equal(DiscordReadyWaitOutcome.Ready, firstResult.Outcome);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_ExternalUnregisterDuringWait_ReturnsCancelledAndReleasesInfrastructure()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        waiter.Register(new DiscordSocketClient());

        Task<DiscordReadyWaitResult> waitTask = Task.Run(async () =>
            await waiter.WaitForReadyAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

        await Task.Delay(50);
        waiter.Unregister();

        DiscordReadyWaitResult result = await waitTask;

        Assert.Equal(DiscordReadyWaitOutcome.Cancelled, result.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }

    [Fact]
    public async Task ProductionReadyWaiter_LateOwnedCleanup_DoesNotAffectSubsequentCycle()
    {
        ProductionDiscordReadyWaiter waiter = new ProductionDiscordReadyWaiter();
        DiscordSocketClient clientA = new DiscordSocketClient();
        DiscordSocketClient clientB = new DiscordSocketClient();

        waiter.Register(clientA);
        Task<DiscordReadyWaitResult> waitA = waiter.WaitForReadyAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult resultA = await waitA;
        Assert.Equal(DiscordReadyWaitOutcome.Ready, resultA.Outcome);

        waiter.Register(clientB);
        Assert.True(waiter.IsReadyHandlerRegistered);

        Task<DiscordReadyWaitResult> waitB = waiter.WaitForReadyAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        waiter.SimulateReadyForTests();
        DiscordReadyWaitResult resultB = await waitB;

        Assert.Equal(DiscordReadyWaitOutcome.Ready, resultB.Outcome);
        Assert.False(waiter.IsReadyHandlerRegistered);
        Assert.Equal(0, DiscordReadyWaitCoordinator.ActiveWaitCount);
    }
}
