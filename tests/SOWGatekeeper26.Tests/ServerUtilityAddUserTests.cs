using System;
using System.Diagnostics;
using System.IO;
using Xunit;

public class ServerUtilityAddUserTests : IDisposable
{
    private readonly Process originalServerProcess;

    public ServerUtilityAddUserTests()
    {
        originalServerProcess = ServerUtility.ServerProcess;
    }

    public void Dispose()
    {
        if (ServerUtility.ServerProcess != null && !ServerUtility.ServerProcess.HasExited)
        {
            try
            {
                ServerUtility.ServerProcess.Kill();
            }
            catch (InvalidOperationException)
            {
            }
        }

        ServerUtility.ServerProcess = originalServerProcess;
    }

    [Fact]
    public void AddUser_PropagatesFailure_WhenStandardInputWriteFails()
    {
        Process process = StartProcessWithClosedStandardInput();
        ServerUtility.ServerProcess = process;

        Exception thrown = Assert.ThrowsAny<Exception>(
            () => ServerUtility.Commands.AddUser("test-user", "test-password"));

        Assert.NotNull(thrown);
        Assert.DoesNotContain("test-password", thrown.Message ?? string.Empty);
    }

    /// <summary>
    /// Starts a short-lived process whose stdin is closed to force write failures.
    /// </summary>
    private static Process StartProcessWithClosedStandardInput()
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        Process process = Process.Start(startInfo);
        process.StandardInput.Close();
        process.WaitForExit(1000);
        return process;
    }
}
