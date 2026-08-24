using System;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;

/// <summary>
/// Authenticates the Discord client during startup.
/// </summary>
public interface IStartupDiscordBootstrap
{
    /// <summary>
    /// Logs in the Discord socket client.
    /// </summary>
    Task LoginAsync(DiscordSocketClient client, string token, CancellationToken cancellationToken);

    /// <summary>
    /// Starts the Discord socket client gateway connection.
    /// </summary>
    Task StartAsync(DiscordSocketClient client, CancellationToken cancellationToken);
}

/// <summary>
/// Waits for the Discord Ready event after handlers are registered.
/// </summary>
public interface IDiscordReadyWaiter
{
    /// <summary>
    /// Registers the Ready handler before StartAsync is called.
    /// </summary>
    void Register(DiscordSocketClient client);

    /// <summary>
    /// Removes the Ready handler after wait completion or cleanup.
    /// </summary>
    void Unregister();

    /// <summary>
    /// Waits until Ready fires, times out, is cancelled, or fails technically.
    /// </summary>
    Task<DiscordReadyWaitResult> WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Validates Discord channels and announces operational availability.
/// </summary>
public interface IChannelCheckService
{
    /// <summary>
    /// Validates all configured channels without announcing availability.
    /// </summary>
    Task<ChannelCheckResult> CheckChannelsAsync();

    /// <summary>
    /// Sends operational availability as a best-effort side effect.
    /// </summary>
    Task<bool> TryAnnounceOperationalAvailabilityAsync();
}

/// <summary>
/// Production Discord authentication used during startup.
/// </summary>
public sealed class ProductionStartupDiscordBootstrap : IStartupDiscordBootstrap
{
    /// <inheritdoc />
    public Task LoginAsync(DiscordSocketClient client, string token, CancellationToken cancellationToken)
    {
        return client.LoginAsync(Discord.TokenType.Bot, token);
    }

    /// <inheritdoc />
    public Task StartAsync(DiscordSocketClient client, CancellationToken cancellationToken)
    {
        return client.StartAsync();
    }
}

/// <summary>
/// Production Ready waiter using the Discord Ready event.
/// </summary>
public sealed class ProductionDiscordReadyWaiter : IDiscordReadyWaiter
{
    private enum ReadyWaiterState
    {
        Idle,
        Registered,
        Waiting
    }

    private sealed class ReadyWaitCycle
    {
        public ReadyWaitCycle(long id)
        {
            Id = id;
            ReadySource = new TaskCompletionSource<DiscordReadyWaitOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public long Id { get; }

        public DiscordSocketClient Client { get; set; }

        public Func<Task> Handler { get; set; }

        public TaskCompletionSource<DiscordReadyWaitOutcome> ReadySource { get; }

        private int readySignaled;

        /// <summary>
        /// Signals Ready once for this cycle.
        /// </summary>
        public void SignalReady()
        {
            if (Interlocked.Exchange(ref readySignaled, 1) != 0)
                return;

            ReadySource.TrySetResult(DiscordReadyWaitOutcome.Ready);
        }

        /// <summary>
        /// Unblocks an active wait after external teardown of this cycle.
        /// </summary>
        public void SignalExternalUnregister()
        {
            ReadySource.TrySetResult(DiscordReadyWaitOutcome.Cancelled);
        }

        /// <summary>
        /// Detaches the Ready handler from the registered client.
        /// </summary>
        public void DetachHandler()
        {
            if (Client == null || Handler == null)
                return;

            try
            {
                Client.Ready -= Handler;
            }
            catch
            {
            }
        }
    }

    private readonly object sync = new object();
    private ReadyWaiterState state = ReadyWaiterState.Idle;
    private long nextCycleId;
    private ReadyWaitCycle currentCycle;
    private ReadyWaitCycle activeWaitCycle;

    /// <summary>
    /// Whether the Ready handler is currently attached to a client.
    /// </summary>
    internal bool IsReadyHandlerRegistered
    {
        get
        {
            lock (sync)
                return currentCycle != null && currentCycle.Client != null && currentCycle.Handler != null;
        }
    }

    /// <inheritdoc />
    public void Register(DiscordSocketClient client)
    {
        if (client == null)
            throw new ArgumentNullException(nameof(client));

        lock (sync)
        {
            if (state == ReadyWaiterState.Waiting)
                throw new InvalidOperationException("Cannot register a Discord client while a Ready wait is active.");

            DisposeCycle(currentCycle);
            currentCycle = CreateCycle(client);
            state = ReadyWaiterState.Registered;
        }
    }

    /// <inheritdoc />
    public void Unregister()
    {
        ReadyWaitCycle cycle;
        bool interruptActiveWait;
        lock (sync)
        {
            cycle = currentCycle;
            if (cycle == null)
                return;

            interruptActiveWait = state == ReadyWaiterState.Waiting && activeWaitCycle == cycle;
            if (interruptActiveWait)
            {
                cycle.SignalExternalUnregister();
                cycle.DetachHandler();
                return;
            }

            DisposeCycle(cycle);
            currentCycle = null;
            activeWaitCycle = null;
            state = ReadyWaiterState.Idle;
        }
    }

    /// <inheritdoc />
    public async Task<DiscordReadyWaitResult> WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ReadyWaitCycle cycle;
        lock (sync)
        {
            if (state != ReadyWaiterState.Registered || currentCycle == null)
                return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TechnicalFailure);

            if (activeWaitCycle != null)
                return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TechnicalFailure);

            cycle = currentCycle;
            activeWaitCycle = cycle;
            state = ReadyWaiterState.Waiting;
        }

        try
        {
            return await DiscordReadyWaitCoordinator.WaitForReadyAsync(cycle.ReadySource.Task, timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CompleteOwnedWaitCycle(cycle);
        }
    }

    /// <summary>
    /// Completes only the wait cycle owned by the caller without touching newer cycles.
    /// </summary>
    private void CompleteOwnedWaitCycle(ReadyWaitCycle cycle)
    {
        lock (sync)
        {
            if (activeWaitCycle != cycle)
                return;

            cycle.DetachHandler();
            currentCycle = null;
            activeWaitCycle = null;
            state = ReadyWaiterState.Idle;
        }
    }

    /// <summary>
    /// Creates a new registration cycle for the given client.
    /// </summary>
    private ReadyWaitCycle CreateCycle(DiscordSocketClient client)
    {
        ReadyWaitCycle cycle = new ReadyWaitCycle(Interlocked.Increment(ref nextCycleId));
        cycle.Client = client;
        cycle.Handler = () =>
        {
            cycle.SignalReady();
            return Task.CompletedTask;
        };
        client.Ready += cycle.Handler;
        return cycle;
    }

    /// <summary>
    /// Detaches and disposes a cycle that is not protected by an active wait owner.
    /// </summary>
    private static void DisposeCycle(ReadyWaitCycle cycle)
    {
        if (cycle == null)
            return;

        cycle.DetachHandler();
    }

    /// <summary>
    /// Simulates a Ready signal for deterministic production waiter tests.
    /// </summary>
    internal void SimulateReadyForTests()
    {
        ReadyWaitCycle cycle;
        lock (sync)
            cycle = currentCycle;

        cycle?.SignalReady();
    }

    /// <summary>
    /// Simulates duplicate Ready signals for deterministic production waiter tests.
    /// </summary>
    internal void SimulateDuplicateReadyForTests()
    {
        SimulateReadyForTests();
        SimulateReadyForTests();
    }

    /// <summary>
    /// Simulates a faulted Ready task for deterministic production waiter tests.
    /// </summary>
    internal void SimulateReadyFaultForTests(Exception exception)
    {
        ReadyWaitCycle cycle;
        lock (sync)
            cycle = currentCycle;

        cycle?.ReadySource.TrySetException(exception ?? new InvalidOperationException("ready fault"));
    }
}

/// <summary>
/// Production channel validation wrapper.
/// </summary>
public sealed class ProductionChannelCheckService : IChannelCheckService
{
    /// <inheritdoc />
    public Task<ChannelCheckResult> CheckChannelsAsync()
    {
        return DiscordUtility.CheckChannelsAsync();
    }

    /// <inheritdoc />
    public Task<bool> TryAnnounceOperationalAvailabilityAsync()
    {
        return DiscordUtility.TryAnnounceOperationalAvailabilityAsync();
    }
}
