using System;
using System.IO;
using Xunit;

public class LoggerTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;

    public LoggerTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalLogFile = Logger.LogFile;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");
    }

    public void Dispose()
    {
        Logger.LogFile = originalLogFile;
        LoggerCore.ResetForTests();

        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    [Fact]
    public void WriteLog_RedactsKnownPassword_FromAuditOutput()
    {
        const string password = "AuditTestPassword!";
        string auditMessage = "[PZServerCommand - add_user] Caller: tester, Params: user," + password;

        Logger.WriteLog(auditMessage, password);

        string logContent = File.ReadAllText(Logger.LogFile);
        Assert.DoesNotContain(password, logContent);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, logContent);
    }

    [Fact]
    public void LogException_DoesNotThrow_WhenStackTraceIsNull()
    {
        var exception = new NullStackTraceException("safe failure");

        Exception thrown = Record.Exception(() => Logger.LogException(exception));

        Assert.Null(thrown);
        string logContent = File.ReadAllText(Logger.LogFile);
        Assert.Contains("Stack trace: (none)", logContent);
    }

    [Fact]
    public void LogException_RedactsKnownPassword_FromExceptionMessageAndAdditionalContext()
    {
        const string password = "ExceptionContextPassword!";
        var exception = new Exception("Command failed with password " + password);
        string additionalContext = "Context also contains " + password;

        Logger.LogException(exception, additionalContext, password);

        string logContent = File.ReadAllText(Logger.LogFile);
        Assert.DoesNotContain(password, logContent);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, logContent);
    }

    /// <summary>
    /// Test double that simulates exceptions without stack trace data.
    /// </summary>
    private sealed class NullStackTraceException : Exception
    {
        public NullStackTraceException(string message) : base(message) { }

        public override string StackTrace => null;
    }
}
