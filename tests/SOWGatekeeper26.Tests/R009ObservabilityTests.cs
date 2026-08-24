using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public class R009ObservabilityTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly string originalLogFile;
    private readonly Action<string> originalAuditSink;

    public R009ObservabilityTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-r009-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        originalLogFile = Logger.LogFile;
        originalAuditSink = OperationAuditLogger.AuditSink;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");
        LoggerCore.ResetForTests();
        OperationAuditLogger.AuditSink = null;
    }

    public void Dispose()
    {
        Logger.LogFile = originalLogFile;
        OperationAuditLogger.AuditSink = originalAuditSink;
        LoggerCore.ResetForTests();
        PzServerCommandWriter.Current = new PzServerCommandWriter();
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    [Fact]
    public async Task Logger_ConcurrentWrites_DoNotInterleaveOrLoseLines()
    {
        LoggerOptions options = LoggerOptions.CreateDefault().Configure(1024 * 1024, 3);
        LoggerCore.Configure(options);

        IEnumerable<Task> tasks = Enumerable.Range(0, 100).Select(index => Task.Run(() =>
            Logger.WriteLog("line-" + index.ToString())));
        await Task.WhenAll(tasks);

        string[] lines = File.ReadAllLines(Logger.LogFile);
        Assert.Equal(100, lines.Length);
        HashSet<string> payloads = new HashSet<string>(lines.Select(line => line.Substring(line.IndexOf("] ", StringComparison.Ordinal) + 2)));
        Assert.Equal(100, payloads.Count);
        for (int index = 0; index < 100; index++)
            Assert.Contains("line-" + index, payloads);
    }

    [Fact]
    public void Logger_RotationOccursAtExactBoundary()
    {
        LoggerOptions options = LoggerOptions.CreateDefault().Configure(4096, 2);
        LoggerCore.Configure(options);
        Logger.WriteLog(new string('a', 3000));
        Logger.WriteLog(new string('b', 3000));

        Assert.True(File.Exists(Logger.LogFile + ".1"));
        Assert.Contains("bbbb", File.ReadAllText(Logger.LogFile));
    }

    [Fact]
    public void Logger_RetentionRemovesOldestArchiveOnlyInsideDirectory()
    {
        LoggerOptions options = LoggerOptions.CreateDefault().Configure(4096, 2);
        LoggerCore.Configure(options);

        for (int index = 0; index < 8; index++)
            Logger.WriteLog(new string('e', 2500) + index);

        IReadOnlyList<string> rotated = LoggerCore.GetRotatedFiles(Logger.LogFile, options);
        Assert.Equal(2, rotated.Count);
        Assert.False(File.Exists(Logger.LogFile + ".3"));
    }

    [Fact]
    public void Logger_OversizedRecord_IsTruncatedWithMarker()
    {
        LoggerOptions options = LoggerOptions.CreateDefault().Configure(4096, 2);
        LoggerCore.Configure(options);
        Logger.WriteLog(new string('x', 5000));

        string content = File.ReadAllText(Logger.LogFile);
        Assert.Contains("[TRUNCATED: record exceeded max log size]", content);
        Assert.True(new FileInfo(Logger.LogFile).Length <= 4096);
    }

    [Fact]
    public void Logger_CreatesOnlyParentDirectory_WhenMissing()
    {
        string nestedLog = Path.Combine(tempDirectory, "nested", "logs", "pzbot.log");
        Logger.LogFile = nestedLog;
        Logger.WriteLog("created");

        Assert.True(File.Exists(nestedLog));
        Assert.True(Directory.Exists(Path.GetDirectoryName(nestedLog)));
    }

    [Fact]
    public void Logger_IoFailure_PropagatesToCaller()
    {
        string blockingFile = Path.Combine(tempDirectory, "blocker");
        File.WriteAllText(blockingFile, "x");
        Logger.LogFile = Path.Combine(blockingFile, "pzbot.log");
        Assert.ThrowsAny<IOException>(() => Logger.WriteLog("should fail"));
    }

    [Fact]
    public async Task Logger_ConcurrentRedaction_DoesNotLeakSecrets()
    {
        const string secret = "ConcurrentSecretValue!";
        IEnumerable<Task> tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            Logger.WriteLog("audit " + secret, secret)));
        await Task.WhenAll(tasks);

        string content = File.ReadAllText(Logger.LogFile);
        Assert.DoesNotContain(secret, content);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, content);
    }

    [Fact]
    public void Logger_LogExceptionNull_DoesNotThrowSecondaryException()
    {
        Exception thrown = Record.Exception(() => Logger.LogException(null));
        Assert.Null(thrown);
        Assert.Contains("null exception", File.ReadAllText(Logger.LogFile), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CorrelationScopes_AreIsolatedAcrossConcurrentTasks()
    {
        ConcurrentBag<string> observed = new ConcurrentBag<string>();
        OperationAuditLogger.AuditSink = observed.Add;

        IEnumerable<Task> tasks = Enumerable.Range(0, 20).Select(index => Task.Run(async () =>
        {
            using (OperationCorrelationContext.BeginScope("discord_command", "op-" + index))
            {
                await Task.Delay(10);
                OperationAuditLogger.LogOperationOutcome("op-" + index, "succeeded");
            }
        }));
        await Task.WhenAll(tasks);

        Assert.Equal(20, observed.Count);
        foreach (string line in observed)
            Assert.Contains("\"operation\":\"op-", line);
    }

    [Fact]
    public void CorrelationScopes_RestoreNestedScopes()
    {
        List<string> ids = new List<string>();
        using (OperationCorrelationContext.BeginScope("discord_command", "outer"))
        {
            ids.Add(OperationCorrelationContext.Current.CorrelationId);
            using (OperationCorrelationContext.BeginScope("discord_command", "inner"))
            {
                ids.Add(OperationCorrelationContext.Current.CorrelationId);
            }

            ids.Add(OperationCorrelationContext.Current.CorrelationId);
        }

        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(ids[0], ids[2]);
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task PzWriter_SerializesConcurrentWrites()
    {
        List<string> lines = new List<string>();
        object gate = new object();
        PzServerCommandWriter.Current = new PzServerCommandWriter(
            () => null,
            line =>
            {
                lock (gate)
                    lines.Add(line);
            },
            () => { });

        IEnumerable<Task> tasks = Enumerable.Range(0, 20).Select(index => Task.Run(() =>
            PzServerCommandWriter.Current.WriteFormattedCommand("pz.test", "cmd-" + index)));
        await Task.WhenAll(tasks);

        Assert.Equal(20, lines.Count);
        Assert.Equal(20, lines.Distinct().Count());
    }

    [Fact]
    public void PzWriter_ServerNotRunning_ReturnsTypedOutcome()
    {
        PzServerCommandWriter.Current = new PzServerCommandWriter(() => null);
        PzServerCommandResult result = PzServerCommandWriter.Current.WriteFormattedCommand("pz.test", "startrain");
        Assert.Equal(PzServerCommandOutcome.ServerNotRunning, result.Outcome);
    }

    [Fact]
    public void PzWriter_InvalidInput_RejectsControlCharacters()
    {
        PzServerCommandResult result = ServerUtility.Commands.ServerCommand("save\rinjected");
        Assert.Equal(PzServerCommandOutcome.InvalidInput, result.Outcome);
    }

    [Fact]
    public void PzWriter_InvalidQuotes_RejectsInjectionInQuotedParameters()
    {
        PzServerCommandResult result = ServerUtility.Commands.BanUser("user\" injected");
        Assert.Equal(PzServerCommandOutcome.InvalidInput, result.Outcome);
    }

    [Fact]
    public async Task PzPresenter_SuccessUsesGreenCheckOnly()
    {
        RecordingPresenterHooks hooks = new RecordingPresenterHooks();
        PzServerCommandPresenter presenter = new PzServerCommandPresenter();
        await presenter.PresentAsync(
            new PzServerCommandResult(PzServerCommandOutcome.Succeeded),
            "ban_user",
            "actor",
            1,
            2,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync);

        Assert.Equal(1, hooks.SuccessCount);
        Assert.Equal(0, hooks.FailureCount);
        Assert.Empty(hooks.Messages);
    }

    [Fact]
    public async Task PzPresenter_FailureUsesSafeMessageWithoutExceptionText()
    {
        RecordingPresenterHooks hooks = new RecordingPresenterHooks();
        PzServerCommandPresenter presenter = new PzServerCommandPresenter();
        Exception secret = new Exception("SensitiveWriteFailureDetails");
        await presenter.PresentAsync(
            new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, secret),
            "server_cmd",
            "actor",
            1,
            2,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync);

        Assert.Equal(0, hooks.SuccessCount);
        Assert.Equal(1, hooks.FailureCount);
        Assert.DoesNotContain("SensitiveWriteFailureDetails", hooks.Messages[0]);
        Assert.Equal(Localization.Get("disc_cmd_pz_write_failed"), hooks.Messages[0]);
    }

    [Fact]
    public async Task PzPresenter_AuxiliaryFailures_DoNotChangePrimaryOutcome()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        RecordingPresenterHooks hooks = new RecordingPresenterHooks { FailAuxiliary = true };
        PzServerCommandPresenter presenter = new PzServerCommandPresenter();
        await presenter.PresentAsync(
            new PzServerCommandResult(PzServerCommandOutcome.Succeeded),
            "kick_user",
            "actor",
            1,
            2,
            hooks.SuccessAsync,
            hooks.FailureAsync,
            hooks.SendAsync);

        Assert.Contains(audits, line => line.Contains("\"outcome\":\"succeeded\"", StringComparison.Ordinal));
    }

    [Fact]
    public void ServerCmd_AuditNeverContainsCommandContent()
    {
        List<string> audits = new List<string>();
        OperationAuditLogger.AuditSink = audits.Add;
        const string secretCommand = "server_cmd_secret_payload";
        PzServerCommandResult result = ServerUtility.Commands.ServerCommand(secretCommand);
        OperationAuditLogger.LogOperationOutcome("server_cmd", "succeeded", freeTextLength: secretCommand.Length);

        Assert.Equal(PzServerCommandOutcome.ServerNotRunning, result.Outcome);
        Assert.DoesNotContain(secretCommand, string.Join('\n', audits));
        Assert.Contains("\"free_text_length\"", audits[0]);
    }

    private sealed class RecordingPresenterHooks
    {
        public int SuccessCount { get; private set; }

        public int FailureCount { get; private set; }

        public List<string> Messages { get; } = new List<string>();

        public bool FailAuxiliary { get; set; }

        public Task SuccessAsync()
        {
            if (FailAuxiliary)
                throw new InvalidOperationException("auxiliary failed");

            SuccessCount++;
            return Task.CompletedTask;
        }

        public Task FailureAsync()
        {
            FailureCount++;
            return Task.CompletedTask;
        }

        public Task SendAsync(string message)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
