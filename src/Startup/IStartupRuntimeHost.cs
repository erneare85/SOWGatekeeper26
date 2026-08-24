using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Records startup side effects for deterministic tests.
/// </summary>
public interface IStartupRuntimeHost
{
    IList<string> Events { get; }

    /// <summary>
    /// Runs the runtime startup phase after successful preflight.
    /// </summary>
    Task<int> RunAsync(StartupPreflightResult preflight, CancellationToken cancellationToken);
}

/// <summary>
/// Allows async shutdown requests to end the infinite wait with a specific exit code.
/// </summary>
public sealed class StartupExitCodeSource
{
    private CancellationTokenSource cancellationTokenSource;

    public StartupExitCode ExitCode { get; private set; } = StartupExitCode.Success;

    public CancellationToken Token => GetTokenSource().Token;

    /// <summary>
    /// Requests process shutdown with the given exit code.
    /// </summary>
    public void RequestExit(StartupExitCode exitCode)
    {
        ExitCode = exitCode;
        GetTokenSource().Cancel();
    }

    private CancellationTokenSource GetTokenSource()
    {
        if (cancellationTokenSource == null)
            cancellationTokenSource = new CancellationTokenSource();

        return cancellationTokenSource;
    }
}
