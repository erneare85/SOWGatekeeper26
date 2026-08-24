using System;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;

/// <summary>
/// Owns Discord client handlers and guarantees idempotent startup cleanup.
/// </summary>
public sealed class StartupRuntimeScope
{
    private readonly DiscordSocketClient client;
    private readonly IDiscordReadyWaiter readyWaiter;
    private readonly StartupExitCodeSource exitCodeSource;
    private readonly StartupRuntimeOrderTracker orderTracker;
    private Func<Exception, Task> disconnectedHandler;
    private int cleanupStarted;

    public StartupRuntimeScope(
        DiscordSocketClient client,
        IDiscordReadyWaiter readyWaiter,
        StartupExitCodeSource exitCodeSource,
        StartupRuntimeOrderTracker orderTracker)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.readyWaiter = readyWaiter ?? throw new ArgumentNullException(nameof(readyWaiter));
        this.exitCodeSource = exitCodeSource ?? throw new ArgumentNullException(nameof(exitCodeSource));
        this.orderTracker = orderTracker;
    }

    /// <summary>
    /// Registers Ready and Disconnected handlers before gateway start.
    /// </summary>
    public void RegisterHandlers()
    {
        readyWaiter.Register(client);
        disconnectedHandler = ex =>
        {
            try
            {
                StartupSafeLogger.LogTechnical(ex, "discord.disconnected", "Discord", "Discord disconnected");
                if (ex?.InnerException != null)
                    StartupSafeLogger.LogTechnical(ex.InnerException, "discord.disconnected.inner", "Discord", "Discord disconnected inner");
            }
            catch
            {
            }

            if (ex?.InnerException != null
                && ex.InnerException.GetType().FullName.IndexOf("Authentication", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                try
                {
                    Console.Error.WriteLine(Localization.Get("err_disc_auth_fail"));
                }
                catch
                {
                }

                try
                {
                    exitCodeSource.RequestExit(StartupExitCode.DiscordAuthenticationFailed);
                }
                catch
                {
                }
            }

            return Task.CompletedTask;
        };

        client.Disconnected += disconnectedHandler;
    }

    /// <summary>
    /// Waits for Discord Ready with a typed result.
    /// </summary>
    public Task<DiscordReadyWaitResult> WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        return readyWaiter.WaitForReadyAsync(timeout, cancellationToken);
    }

    /// <summary>
    /// Maps a Ready wait result to an exit code when startup must stop.
    /// </summary>
    public int? ResolveExitCode(DiscordReadyWaitResult readyResult)
    {
        if (readyResult == null)
            return (int)StartupExitCode.UnexpectedFailure;

        switch (readyResult.Outcome)
        {
            case DiscordReadyWaitOutcome.Ready:
                return null;
            case DiscordReadyWaitOutcome.TimedOut:
                Console.Error.WriteLine("Discord Ready event was not received before the startup timeout.");
                return (int)StartupExitCode.DiscordReadyTimedOut;
            case DiscordReadyWaitOutcome.Cancelled:
                return (int)exitCodeSource.ExitCode;
            case DiscordReadyWaitOutcome.TechnicalFailure:
                if (readyResult.TechnicalException != null)
                {
                    StartupSafeLogger.LogTechnical(
                        readyResult.TechnicalException,
                        "discord.ready_wait_failed",
                        "Discord",
                        "Discord Ready wait failed");
                }

                return (int)StartupExitCode.UnexpectedFailure;
            default:
                return (int)StartupExitCode.UnexpectedFailure;
        }
    }

    /// <summary>
    /// Waits for shutdown cancellation and cleans up once requested.
    /// </summary>
    public async Task<int> WaitForShutdownAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return (int)StartupExitCode.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await ExitAsync((int)exitCodeSource.ExitCode);
        }
    }

    /// <summary>
    /// Performs idempotent cleanup and returns the requested exit code.
    /// </summary>
    public async Task<int> ExitAsync(int exitCode)
    {
        await CleanupAsync();
        return exitCode;
    }

    /// <summary>
    /// Cleans up Discord handlers, scheduler state and startup flags.
    /// </summary>
    public async Task CleanupAsync()
    {
        if (Interlocked.Exchange(ref cleanupStarted, 1) != 0)
            return;

        ApplicationStartupFlags.IsOperational = false;
        ApplicationStartupFlags.IsSetupMode = false;

        try
        {
            readyWaiter.Unregister();
        }
        catch
        {
        }

        if (client != null && disconnectedHandler != null)
        {
            try
            {
                client.Disconnected -= disconnectedHandler;
            }
            catch
            {
            }

            disconnectedHandler = null;
        }

        try
        {
            Scheduler.Stop();
            Scheduler.Clear();
            Scheduler.Dispose();
        }
        catch
        {
        }

        DiscordUtility.ResetStartupState();

        try
        {
            Application.CommandHandler?.Teardown();
        }
        catch
        {
        }

        if (client == null)
            return;

        try
        {
            await client.StopAsync();
        }
        catch
        {
        }

        try
        {
            await client.LogoutAsync();
        }
        catch
        {
        }
    }
}
