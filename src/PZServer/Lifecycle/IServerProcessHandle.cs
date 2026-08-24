using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Testable abstraction over a running PZ server process instance.
/// </summary>
public interface IServerProcessHandle
{
    bool HasExited { get; }

    /// <summary>
    /// Writes a console line to the server process standard input.
    /// </summary>
    void WriteLine(string line);

    /// <summary>
    /// Flushes the server process standard input stream.
    /// </summary>
    void Flush();

    /// <summary>
    /// Attempts to terminate the process, optionally including its child tree.
    /// </summary>
    void Kill(bool entireProcessTree);

    /// <summary>
    /// Waits until the process exits, the timeout elapses, or the token is cancelled.
    /// </summary>
    Task<ProcessExitWaitResult> WaitForExitAsync(int timeoutMilliseconds, CancellationToken cancellationToken);
}
