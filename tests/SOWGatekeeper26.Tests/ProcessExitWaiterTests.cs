using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public class ProcessExitWaiterTests
{
    [Fact]
    public async Task WaitAsync_ReturnsExited_WhenProcessAlreadyExited()
    {
        ProcessExitWaitResult result = await ProcessExitWaiter.WaitAsync(
            _ => Task.CompletedTask,
            () => true,
            1000,
            CancellationToken.None);

        Assert.Equal(ProcessExitWaitResult.Exited, result);
    }

    [Fact]
    public async Task WaitAsync_ReturnsTimedOut_AndCancelsInternalWait()
    {
        CancellationToken observedToken = default;
        ProcessExitWaitResult result = await ProcessExitWaiter.WaitAsync(
            token =>
            {
                observedToken = token;
                return Task.Delay(Timeout.Infinite, token);
            },
            () => false,
            30,
            CancellationToken.None);

        Assert.Equal(ProcessExitWaitResult.TimedOut, result);
        Assert.True(observedToken.IsCancellationRequested);
    }

    [Fact]
    public async Task WaitAsync_ReturnsCancelled_WhenCallerTokenIsAlreadyCancelled()
    {
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ProcessExitWaitResult result = await ProcessExitWaiter.WaitAsync(
            token => Task.Delay(Timeout.Infinite, token),
            () => false,
            1000,
            cancellation.Token);

        Assert.Equal(ProcessExitWaitResult.Cancelled, result);
    }

    [Fact]
    public async Task WaitAsync_ReturnsExited_AtTimeoutBoundary_WhenProcessExitsLate()
    {
        bool exited = false;
        ProcessExitWaitResult result = await ProcessExitWaiter.WaitAsync(
            token => Task.Delay(Timeout.Infinite, token),
            () => exited,
            30,
            CancellationToken.None);

        exited = true;
        Assert.Equal(ProcessExitWaitResult.TimedOut, result);

        ProcessExitWaitResult boundaryResult = await ProcessExitWaiter.WaitAsync(
            _ => Task.CompletedTask,
            () => exited,
            30,
            CancellationToken.None);
        Assert.Equal(ProcessExitWaitResult.Exited, boundaryResult);
    }

    [Fact]
    public async Task WaitAsync_PropagatesTechnicalFault_FromWaitDelegate()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessExitWaiter.WaitAsync(
            _ => throw new InvalidOperationException("wait api failed"),
            () => false,
            1000,
            CancellationToken.None));
    }
}
