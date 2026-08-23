using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

public class AddUserCommandFlowTests
{
    private const string Password = "FlowTestPassword!";

    [Fact]
    public async Task ExecuteAsync_AddsSuccessReactionAndDeletesMessage_OnHappyPath()
    {
        var state = new FlowTestState();

        AddUserCommandFlow flow = CreateFlow(state);
        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.True(result.Succeeded);
        Assert.Null(result.OperationException);
        Assert.Equal(1, state.SuccessReactionCount);
        Assert.Equal(0, state.FailureReactionCount);
        Assert.Equal(1, state.DeleteAttemptCount);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, state.AuditLog);
        Assert.DoesNotContain(Password, state.AuditLog);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotAddSuccessReaction_WhenServerWriteFails()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true
        };

        AddUserCommandFlow flow = CreateFlow(state);
        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.False(result.Succeeded);
        Assert.NotNull(result.OperationException);
        Assert.Equal(0, state.SuccessReactionCount);
        Assert.Equal(1, state.FailureReactionCount);
        Assert.Equal(1, state.DeleteAttemptCount);
        Assert.DoesNotContain(Password, state.OperationFailureLog);
        Assert.Equal(Password, state.OperationFailureKnownSecret);
    }

    [Fact]
    public async Task ExecuteAsync_AttemptsDeleteAfterHappyPath()
    {
        var state = new FlowTestState();
        AddUserCommandFlow flow = CreateFlow(state);

        await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.Equal(new[] { "add_user", "audit", "success", "delete" }, state.Events);
    }

    [Fact]
    public async Task ExecuteAsync_AttemptsDelete_WhenServerWriteFails()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.Contains("delete", state.Events);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreservesOperationFailure_WhenDeleteAlsoFails()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true,
            ThrowOnDelete = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.False(result.Succeeded);
        Assert.IsType<InvalidOperationException>(result.OperationException);
        Assert.Equal(1, state.DeleteAttemptCount);
        Assert.Contains("InvalidOperationException", state.DeleteFailureLog);
        Assert.DoesNotContain(Password, state.DeleteFailureLog);
        Assert.DoesNotContain(Password, state.OperationFailureLog);
    }

    [Fact]
    public async Task ExecuteAsync_RedactsPassword_FromOperationExceptionMessage()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-flow-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        string originalLogFile = Logger.LogFile;
        Logger.LogFile = Path.Combine(tempDirectory, "pzbot.log");

        try
        {
            var flow = new AddUserCommandFlow(
                (_, password) => { throw new InvalidOperationException("failed with " + password); });

            AddUserCommandResult result = await flow.ExecuteAsync(
                "admin",
                "player",
                Password,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => Task.CompletedTask);

            Assert.False(result.Succeeded);
            string logContent = File.ReadAllText(Logger.LogFile);
            Assert.Contains(SecretSanitizer.RedactedPlaceholder, logContent);
            Assert.DoesNotContain(Password, logContent);
        }
        finally
        {
            Logger.LogFile = originalLogFile;
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_PreservesOriginalServerFailure_WhenFailureReactionAlsoFails()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true,
            ThrowOnFailureReaction = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.False(result.Succeeded);
        Assert.Equal("Simulated server write failure.", result.OperationException.Message);
        Assert.Contains("Failure reaction failed.", state.AuxiliaryFailureLog);
        Assert.DoesNotContain("Server write failed.", state.AuxiliaryFailureLog);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreservesOriginalServerFailure_WhenFailureNoticeAlsoFails()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true,
            ThrowOnFailureNotice = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync(),
            () => state.RecordFailureNoticeAsync());

        Assert.False(result.Succeeded);
        Assert.Equal("Simulated server write failure.", result.OperationException.Message);
        Assert.Contains("Operation failure notice failed.", state.AuxiliaryFailureLog);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotLabelAuditFailure_AsServerWriteFailure()
    {
        var state = new FlowTestState
        {
            ThrowOnAuditLog = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.Null(result.OperationException);
        Assert.True(result.Succeeded);
        Assert.Contains("Audit log failed.", state.AuxiliaryFailureLog);
        Assert.DoesNotContain("Server write failed.", state.OperationFailureLog);
        Assert.DoesNotContain("Server write failed.", state.AuxiliaryFailureLog);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreservesPzFailure_WhenOperationFailureLoggerThrows()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true,
            ThrowOnOperationFailureLog = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.False(result.Succeeded);
        Assert.Equal("Simulated server write failure.", result.OperationException.Message);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_PreservesPzFailure_WhenFailureReactionAndAuxiliaryLoggerThrow()
    {
        var state = new FlowTestState
        {
            ThrowOnAddUser = true,
            ThrowOnFailureReaction = true,
            ThrowOnAuxiliaryFailureLog = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.False(result.Succeeded);
        Assert.Equal("Simulated server write failure.", result.OperationException.Message);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotEscape_WhenDeleteAndDeleteFailureLoggerThrow()
    {
        var state = new FlowTestState
        {
            ThrowOnDelete = true,
            ThrowOnDeleteFailureLog = true
        };
        AddUserCommandFlow flow = CreateFlow(state);
        AddUserCommandResult result = null;

        Exception thrown = await Record.ExceptionAsync(async () =>
        {
            result = await flow.ExecuteAsync(
                "admin",
                "player",
                Password,
                () => state.RecordSuccessReactionAsync(),
                () => state.RecordFailureReactionAsync(),
                () => state.RecordDeleteAsync());
        });

        Assert.Null(thrown);
        Assert.NotNull(result);
        Assert.True(result.Succeeded);
        Assert.Null(result.OperationException);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_KeepsSucceededTrue_WhenSuccessReactionFails()
    {
        var state = new FlowTestState
        {
            ThrowOnSuccessReaction = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.True(result.Succeeded);
        Assert.Null(result.OperationException);
        Assert.Contains("Success reaction failed.", state.AuxiliaryFailureLog);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_KeepsSucceededTrue_WhenAuditAndAuxiliaryLoggerFail()
    {
        var state = new FlowTestState
        {
            ThrowOnAuditLog = true,
            ThrowOnAuxiliaryFailureLog = true
        };
        AddUserCommandFlow flow = CreateFlow(state);

        AddUserCommandResult result = await flow.ExecuteAsync(
            "admin",
            "player",
            Password,
            () => state.RecordSuccessReactionAsync(),
            () => state.RecordFailureReactionAsync(),
            () => state.RecordDeleteAsync());

        Assert.True(result.Succeeded);
        Assert.Null(result.OperationException);
        Assert.Equal(1, state.DeleteAttemptCount);
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotLeakPassword_InLogsOrFallback_WhenLoggersThrow()
    {
        TextWriter originalError = Console.Error;
        var capturedError = new StringWriter();

        try
        {
            Console.SetError(capturedError);

            var flow = new AddUserCommandFlow(
                (_, password) => { throw new InvalidOperationException("failed with " + password); },
                logOperationFailure: (_, __, ___) => { throw new IOException("logger unavailable"); },
                logAuxiliaryFailure: (_, __) => { throw new IOException("logger unavailable"); },
                writeDeleteFailureLog: _ => { throw new IOException("logger unavailable"); });

            AddUserCommandResult result = await flow.ExecuteAsync(
                "admin",
                "player",
                Password,
                () => Task.CompletedTask,
                () => Task.CompletedTask,
                () => { throw new InvalidOperationException("delete failed " + Password); });

            Assert.False(result.Succeeded);
            string fallbackOutput = capturedError.ToString();
            Assert.DoesNotContain(Password, fallbackOutput);
            Assert.Contains("operation failure", fallbackOutput);
            Assert.Contains("delete failure log", fallbackOutput);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    /// <summary>
    /// Builds a flow wired to an in-memory test double.
    /// </summary>
    private static AddUserCommandFlow CreateFlow(FlowTestState state)
    {
        return new AddUserCommandFlow(
            (username, password) =>
            {
                state.Events.Add("add_user");
                if (state.ThrowOnAddUser)
                    throw new InvalidOperationException("Simulated server write failure.");

                if (password != Password)
                    throw new InvalidOperationException("Unexpected password in test double.");
            },
            message =>
            {
                state.Events.Add("audit");
                if (state.ThrowOnAuditLog)
                    throw new InvalidOperationException("Simulated audit log failure.");

                state.AuditLog = message;
            },
            (exception, message, knownSecret) =>
            {
                if (state.ThrowOnOperationFailureLog)
                    throw new IOException("Simulated operation failure logger error.");

                state.Events.Add("operation_failure");
                state.OperationFailureLog = exception.GetType().FullName + ":" + message;
                state.OperationFailureKnownSecret = knownSecret;
            },
            (exception, message) =>
            {
                if (state.ThrowOnAuxiliaryFailureLog)
                    throw new IOException("Simulated auxiliary failure logger error.");

                state.Events.Add("auxiliary_failure");
                state.AuxiliaryFailureLog = exception.GetType().FullName + ":" + message;
            },
            errorType =>
            {
                if (state.ThrowOnDeleteFailureLog)
                    throw new IOException("Simulated delete failure logger error.");

                state.DeleteFailureLog = errorType;
            });
    }

    private sealed class FlowTestState
    {
        public bool ThrowOnAddUser { get; set; }

        public bool ThrowOnAuditLog { get; set; }

        public bool ThrowOnDelete { get; set; }

        public bool ThrowOnFailureReaction { get; set; }

        public bool ThrowOnFailureNotice { get; set; }

        public bool ThrowOnSuccessReaction { get; set; }

        public bool ThrowOnOperationFailureLog { get; set; }

        public bool ThrowOnAuxiliaryFailureLog { get; set; }

        public bool ThrowOnDeleteFailureLog { get; set; }

        public int SuccessReactionCount { get; private set; }

        public int FailureReactionCount { get; private set; }

        public int DeleteAttemptCount { get; private set; }

        public string AuditLog { get; set; } = string.Empty;

        public string OperationFailureLog { get; set; } = string.Empty;

        public string OperationFailureKnownSecret { get; set; } = string.Empty;

        public string AuxiliaryFailureLog { get; set; } = string.Empty;

        public string DeleteFailureLog { get; set; } = string.Empty;

        public List<string> Events { get; } = new List<string>();

        public Task RecordSuccessReactionAsync()
        {
            if (ThrowOnSuccessReaction)
                throw new InvalidOperationException("Simulated success reaction error.");

            SuccessReactionCount++;
            Events.Add("success");
            return Task.CompletedTask;
        }

        public Task RecordFailureReactionAsync()
        {
            FailureReactionCount++;
            if (ThrowOnFailureReaction)
                throw new InvalidOperationException("Simulated failure reaction error.");

            return Task.CompletedTask;
        }

        public Task RecordFailureNoticeAsync()
        {
            if (ThrowOnFailureNotice)
                throw new InvalidOperationException("Simulated failure notice error.");

            return Task.CompletedTask;
        }

        public Task RecordDeleteAsync()
        {
            DeleteAttemptCount++;
            Events.Add("delete");

            if (ThrowOnDelete)
                throw new InvalidOperationException("Simulated delete failure.");

            return Task.CompletedTask;
        }
    }
}
