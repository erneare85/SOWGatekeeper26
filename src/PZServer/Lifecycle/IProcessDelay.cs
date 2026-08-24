using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Injectable delay primitive to avoid real long waits in tests.
/// </summary>
public interface IProcessDelay
{
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}
