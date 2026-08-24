using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Shared cancellable wait primitive used by the production Ready waiter.
/// </summary>
internal static class DiscordReadyWaitCoordinator
{
    private static int activeWaitCount;

    /// <summary>
    /// Number of in-flight Ready waits; used by tests to verify cleanup.
    /// </summary>
    internal static int ActiveWaitCount => Volatile.Read(ref activeWaitCount);

    /// <summary>
    /// Waits for Ready, timeout or external cancellation without leaving pending delay tasks.
    /// </summary>
    internal static async Task<DiscordReadyWaitResult> WaitForReadyAsync(
        Task<DiscordReadyWaitOutcome> readyTask,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref activeWaitCount);
        try
        {
            using CancellationTokenSource timeoutSource = new CancellationTokenSource(timeout);
            using CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

            try
            {
                DiscordReadyWaitOutcome outcome = await readyTask.WaitAsync(linkedSource.Token).ConfigureAwait(false);
                return new DiscordReadyWaitResult(outcome);
            }
            catch (OperationCanceledException)
            {
                if (readyTask.IsCompletedSuccessfully)
                    return new DiscordReadyWaitResult(readyTask.Result);

                if (cancellationToken.IsCancellationRequested)
                    return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.Cancelled);

                return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TimedOut);
            }
        }
        catch (Exception ex)
        {
            return new DiscordReadyWaitResult(DiscordReadyWaitOutcome.TechnicalFailure, ex);
        }
        finally
        {
            Interlocked.Decrement(ref activeWaitCount);
        }
    }
}
