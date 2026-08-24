using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Production adapter over <see cref="Process"/> for lifecycle coordination.
/// </summary>
public sealed class SystemServerProcessHandle : IServerProcessHandle
{
    private readonly Process process;

    public SystemServerProcessHandle(Process process)
    {
        this.process = process ?? throw new ArgumentNullException(nameof(process));
    }

    public Process Process => process;

    public bool HasExited => process.HasExited;

    public void WriteLine(string line)
    {
        process.StandardInput.WriteLine(line);
    }

    public void Flush()
    {
        process.StandardInput.Flush();
    }

    public void Kill(bool entireProcessTree)
    {
        process.Kill(entireProcessTree);
    }

    /// <summary>
    /// Waits for exit using linked timeout cancellation without leaving orphan wait tasks.
    /// </summary>
    public Task<ProcessExitWaitResult> WaitForExitAsync(int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        return ProcessExitWaiter.WaitAsync(
            token => process.WaitForExitAsync(token),
            () => process.HasExited,
            timeoutMilliseconds,
            cancellationToken);
    }
}
