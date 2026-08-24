using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Real-time delay implementation for production lifecycle waits.
/// </summary>
public sealed class SystemProcessDelay : IProcessDelay
{
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return Task.Delay(delay, cancellationToken);
    }
}
