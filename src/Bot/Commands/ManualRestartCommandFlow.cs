using System;

/// <summary>
/// Executes manual restart commands with separated primary schedule mutation and auxiliary server messaging.
/// </summary>
public sealed class ManualRestartCommandFlow
{
    /// <summary>
    /// Result of a manual restart command with stable audit outcomes.
    /// </summary>
    public sealed class RestartOperationResult
    {
        public RestartOperationResult(
            bool primarySucceeded,
            uint restartInMinutes,
            PzServerCommandResult auxiliaryResult,
            Exception primaryException = null)
        {
            PrimarySucceeded = primarySucceeded;
            RestartInMinutes = restartInMinutes;
            AuxiliaryResult = auxiliaryResult;
            PrimaryException = primaryException;
        }

        public bool PrimarySucceeded { get; }

        public uint RestartInMinutes { get; }

        public PzServerCommandResult AuxiliaryResult { get; }

        public Exception PrimaryException { get; }

        /// <summary>
        /// Stable audit outcome separating primary success from auxiliary server message failures.
        /// </summary>
        public string AuditOutcome
        {
            get
            {
                if (!PrimarySucceeded)
                    return "failed";

                if (AuxiliaryResult != null && !AuxiliaryResult.IsSuccess)
                    return "succeeded_with_warning";

                return "succeeded";
            }
        }

        /// <summary>
        /// Failure category for audit logging.
        /// </summary>
        public string FailureCategory
        {
            get
            {
                if (!PrimarySucceeded && PrimaryException != null)
                    return PrimaryException.GetType().FullName;

                if (AuxiliaryResult != null && !AuxiliaryResult.IsSuccess)
                    return AuxiliaryResult.Outcome.ToString();

                return null;
            }
        }
    }

    /// <summary>
    /// Executes initiate-restart primary mutation and auxiliary server messaging in order.
    /// </summary>
    public RestartOperationResult ExecuteInitiate(
        Func<uint> primaryMutation,
        Func<uint, string> buildServerMessage,
        Func<string, PzServerCommandResult> sendServerMessage)
    {
        uint restartInMinutes;
        try
        {
            restartInMinutes = primaryMutation();
        }
        catch (Exception ex)
        {
            return new RestartOperationResult(false, 0, null, ex);
        }

        PzServerCommandResult auxiliary = ExecuteAuxiliaryMessage(
            () => buildServerMessage(restartInMinutes),
            sendServerMessage);
        return new RestartOperationResult(true, restartInMinutes, auxiliary);
    }

    /// <summary>
    /// Executes abort-restart primary mutation and auxiliary server messaging in order.
    /// </summary>
    public RestartOperationResult ExecuteAbort(
        Action primaryMutation,
        Func<string> buildServerMessage,
        Func<string, PzServerCommandResult> sendServerMessage)
    {
        try
        {
            primaryMutation();
        }
        catch (Exception ex)
        {
            return new RestartOperationResult(false, 0, null, ex);
        }

        PzServerCommandResult auxiliary = ExecuteAuxiliaryMessage(buildServerMessage, sendServerMessage);
        return new RestartOperationResult(true, 0, auxiliary);
    }

  /// <summary>
  /// Runs auxiliary server messaging without changing a confirmed primary outcome.
  /// </summary>
    private static PzServerCommandResult ExecuteAuxiliaryMessage(
        Func<string> buildServerMessage,
        Func<string, PzServerCommandResult> sendServerMessage)
    {
        try
        {
            return sendServerMessage(buildServerMessage());
        }
        catch (Exception ex)
        {
            return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure, ex);
        }
    }
}
