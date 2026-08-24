using System;
using System.Threading.Tasks;

/// <summary>
/// Orchestrates the sensitive !add_user command while keeping deletion best-effort in all outcomes.
/// </summary>
public sealed class AddUserCommandFlow
{
    private const string ServerWriteFailureContext = "[PZServerCommand - add_user] Server write failed.";

    private readonly Action<string, string> addUserAction;
    private readonly Action<string> writeAuditLog;
    private readonly Action<Exception, string, string> logOperationFailure;
    private readonly Action<Exception, string> logAuxiliaryFailure;
    private readonly Action<string> writeDeleteFailureLog;

    /// <summary>
    /// Creates a flow with production defaults or injectable collaborators for tests.
    /// </summary>
    /// <param name="addUserAction">Writes the add-user command to the server process.</param>
    /// <param name="writeAuditLog">Persists the sanitized audit line.</param>
    /// <param name="logOperationFailure">Records PZ server write failures with optional secret redaction.</param>
    /// <param name="logAuxiliaryFailure">Records non-PZ auxiliary step failures.</param>
    /// <param name="writeDeleteFailureLog">Records delete failures using only the exception type name.</param>
    public AddUserCommandFlow(
        Action<string, string> addUserAction = null,
        Action<string> writeAuditLog = null,
        Action<Exception, string, string> logOperationFailure = null,
        Action<Exception, string> logAuxiliaryFailure = null,
        Action<string> writeDeleteFailureLog = null)
    {
        this.addUserAction = addUserAction ?? ServerUtility.Commands.AddUser;
        this.writeAuditLog = writeAuditLog ?? (message => Logger.WriteLog(message));
        this.logOperationFailure = logOperationFailure
            ?? ((exception, message, knownSecret) => Logger.LogException(exception, message, knownSecret));
        this.logAuxiliaryFailure = logAuxiliaryFailure
            ?? ((exception, message) => Logger.LogException(exception, message));
        this.writeDeleteFailureLog = writeDeleteFailureLog
            ?? (errorType => Logger.WriteLog(
                string.Format(
                    "[PZServerCommand - add_user] Could not delete command message. Error type: {0}",
                    errorType)));
    }

    /// <summary>
    /// Runs the add-user operation, reactions, audit logging and always attempts message deletion.
    /// </summary>
    /// <param name="callerDisplay">Discord caller identifier for audit logs.</param>
    /// <param name="username">Project Zomboid username.</param>
    /// <param name="password">Project Zomboid password used only for the server write and operation-failure redaction.</param>
    /// <param name="addSuccessReactionAsync">Adds the success reaction after a confirmed server write.</param>
    /// <param name="addFailureReactionAsync">Adds the failure reaction when the server write fails.</param>
    /// <param name="deleteCommandMessageAsync">Deletes the original Discord command message.</param>
    /// <param name="notifyOperationFailureAsync">Optional safe Discord notice for operation failure.</param>
    public async Task<AddUserCommandResult> ExecuteAsync(
        string callerDisplay,
        string username,
        string password,
        Func<Task> addSuccessReactionAsync,
        Func<Task> addFailureReactionAsync,
        Func<Task> deleteCommandMessageAsync,
        Func<Task> notifyOperationFailureAsync = null)
    {
        Exception operationException = null;
        bool succeeded = false;

        try
        {
            try
            {
                addUserAction(username, password);
                succeeded = true;
            }
            catch (Exception ex)
            {
                operationException = ex;
                OperationAuditLogger.TryLogOperationOutcome(
                    "add_user",
                    "write_failed",
                    "discord_command",
                    "WriteFailed",
                    callerDisplay);
                await RunAuxiliaryStepAsync(addFailureReactionAsync, "Failure reaction failed.");
                SafeLogOperationFailure(ex, ServerWriteFailureContext, password);
                await RunAuxiliaryStepAsync(notifyOperationFailureAsync, "Operation failure notice failed.");
            }

            if (succeeded)
            {
                OperationAuditLogger.TryLogOperationOutcome(
                    "add_user",
                    "succeeded",
                    "discord_command",
                    null,
                    callerDisplay);

                try
                {
                    writeAuditLog(BuildAuditMessage(callerDisplay, username));
                }
                catch (Exception ex)
                {
                    SafeLogAuxiliaryFailure(ex, "[PZServerCommand - add_user] Audit log failed.");
                }

                try
                {
                    await addSuccessReactionAsync();
                }
                catch (Exception ex)
                {
                    SafeLogAuxiliaryFailure(ex, "[PZServerCommand - add_user] Success reaction failed.");
                }
            }
        }
        finally
        {
            await TryDeleteCommandMessageAsync(deleteCommandMessageAsync);
        }

        return new AddUserCommandResult(succeeded, operationException);
    }

    /// <summary>
    /// Builds the audit line with an explicit redacted password placeholder.
    /// </summary>
    private static string BuildAuditMessage(string callerDisplay, string username)
    {
        return string.Format(
            "[PZServerCommand - add_user] Caller: {0}, Params: {1},{2}",
            callerDisplay,
            username,
            SecretSanitizer.RedactedPlaceholder);
    }

    /// <summary>
    /// Runs a Discord-side auxiliary step without replacing the original PZ operation outcome.
    /// </summary>
    private async Task RunAuxiliaryStepAsync(Func<Task> stepAsync, string failureContext)
    {
        if (stepAsync == null)
            return;

        try
        {
            await stepAsync();
        }
        catch (Exception ex)
        {
            SafeLogAuxiliaryFailure(ex, "[PZServerCommand - add_user] " + failureContext);
        }
    }

    /// <summary>
    /// Records a PZ operation failure without letting logger errors replace the original outcome.
    /// </summary>
    private void SafeLogOperationFailure(Exception operationException, string context, string knownSecret)
    {
        try
        {
            logOperationFailure(operationException, context, knownSecret);
        }
        catch (Exception loggingException)
        {
            TryConsoleFallback("operation failure", operationException.GetType().FullName, loggingException.GetType().FullName);
        }
    }

    /// <summary>
    /// Records an auxiliary failure without letting logger errors replace the original outcome.
    /// </summary>
    private void SafeLogAuxiliaryFailure(Exception auxiliaryException, string context)
    {
        try
        {
            logAuxiliaryFailure(auxiliaryException, context);
        }
        catch (Exception loggingException)
        {
            TryConsoleFallback("auxiliary failure", auxiliaryException.GetType().FullName, loggingException.GetType().FullName);
        }
    }

    /// <summary>
    /// Deletes the command message without masking the original operation outcome.
    /// </summary>
    private async Task TryDeleteCommandMessageAsync(Func<Task> deleteCommandMessageAsync)
    {
        try
        {
            await deleteCommandMessageAsync();
        }
        catch (Exception deleteException)
        {
            SafeWriteDeleteFailureLog(deleteException.GetType().FullName);
        }
    }

    /// <summary>
    /// Records delete failures without throwing from the finally block.
    /// </summary>
    private void SafeWriteDeleteFailureLog(string errorType)
    {
        try
        {
            writeDeleteFailureLog(errorType);
        }
        catch (Exception loggingException)
        {
            TryConsoleFallback("delete failure log", errorType, loggingException.GetType().FullName);
        }
    }

    /// <summary>
    /// Minimal non-secret fallback when file logging is unavailable for this command flow.
    /// </summary>
    private static void TryConsoleFallback(string step, string primaryErrorType, string loggingErrorType)
    {
        try
        {
            Console.Error.WriteLine(
                string.Format(
                    "[PZServerCommand - add_user] Could not record {0}. Primary error type: {1}. Logging error type: {2}",
                    step,
                    primaryErrorType,
                    loggingErrorType));
        }
        catch
        {
        }
    }
}

/// <summary>
/// Outcome of an !add_user command execution.
/// </summary>
public sealed class AddUserCommandResult
{
    public AddUserCommandResult(bool succeeded, Exception operationException)
    {
        Succeeded = succeeded;
        OperationException = operationException;
    }

    /// <summary>
    /// True only when the PZ server write completed without throwing.
    /// </summary>
    public bool Succeeded { get; }

    /// <summary>
    /// The original PZ server write exception, when present.
    /// </summary>
    public Exception OperationException { get; }
}
