using System;
using System.Diagnostics;
using System.IO;

/// <summary>
/// Starts real PZ server processes using <see cref="ProcessStartInfo"/>.
/// </summary>
public sealed class SystemServerProcessFactory : IServerProcessFactory
{
    public IServerProcessHandle Start(string serverBatchPath)
    {
        if (!File.Exists(serverBatchPath))
            return null;

        var startInfo = new ProcessStartInfo(serverBatchPath)
        {
            RedirectStandardInput = true,
            UseShellExecute = false
        };

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return null;

        return new SystemServerProcessHandle(process);
    }
}
