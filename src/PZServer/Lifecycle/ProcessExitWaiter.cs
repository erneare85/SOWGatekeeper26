using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Waits for process exit with linked timeout cancellation and no orphan wait tasks.
/// </summary>
public static class ProcessExitWaiter
{
    /// <summary>
    /// Waits until the process exits, the timeout elapses, or the caller token is cancelled.
    /// </summary>
    public static async Task<ProcessExitWaitResult> WaitAsync(
        Func<CancellationToken, Task> waitForExitAsync,
        Func<bool> hasExited,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (hasExited())
            return ProcessExitWaitResult.Exited;

        if (cancellationToken.IsCancellationRequested)
            return ResolveAfterCallerCancellation(hasExited);

        using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(timeoutMilliseconds);

            try
            {
                await waitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ResolveAfterCallerCancellation(hasExited);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                return hasExited() ? ProcessExitWaitResult.Exited : ProcessExitWaitResult.TimedOut;
            }

            return hasExited() ? ProcessExitWaitResult.Exited : ProcessExitWaitResult.TimedOut;
        }
    }

    /// <summary>
    /// Re-checks exit state after caller cancellation so a late exit is not reported as cancelled.
    /// </summary>
    private static ProcessExitWaitResult ResolveAfterCallerCancellation(Func<bool> hasExited)
    {
        return hasExited() ? ProcessExitWaitResult.Exited : ProcessExitWaitResult.Cancelled;
    }
}
