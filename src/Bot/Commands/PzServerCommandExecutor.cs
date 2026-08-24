using System;

/// <summary>
/// Executes PZ command delegates with stable unexpected-failure mapping.
/// </summary>
internal static class PzServerCommandExecutor
{
    /// <summary>
    /// Runs a command delegate and converts unexpected exceptions into typed results.
    /// </summary>
    internal static PzServerCommandResult ExecuteSafely(Func<PzServerCommandResult> execute)
    {
        if (execute == null)
            return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure);

        try
        {
            return execute() ?? new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure);
        }
        catch (Exception ex)
        {
            return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure, ex);
        }
    }
}
