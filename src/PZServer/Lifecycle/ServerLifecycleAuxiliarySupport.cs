using System;

/// <summary>
/// Best-effort helpers for lifecycle auxiliary callbacks that must not change process outcomes.
/// </summary>
internal static class ServerLifecycleAuxiliarySupport
{
    /// <summary>
    /// Invokes a callback without letting its failure escape to lifecycle callers.
    /// </summary>
    public static void TryRun(Action callback, string callbackName)
    {
        if (callback == null)
            return;

        try
        {
            callback();
        }
        catch (Exception auxiliaryException)
        {
            TryConsoleFallback(callbackName, auxiliaryException.GetType().FullName);
        }
    }

    /// <summary>
    /// Invokes a callback with one argument without letting its failure escape.
    /// </summary>
    public static void TryRun<T>(Action<T> callback, T argument, string callbackName)
    {
        if (callback == null)
            return;

        try
        {
            callback(argument);
        }
        catch (Exception auxiliaryException)
        {
            TryConsoleFallback(callbackName, auxiliaryException.GetType().FullName);
        }
    }

    /// <summary>
    /// Records a technical lifecycle failure without letting logger errors escape.
    /// </summary>
    public static void TryLogTechnicalException(
        Action<Exception, string> logTechnicalException,
        Exception technicalException,
        string context)
    {
        if (technicalException == null || logTechnicalException == null)
            return;

        try
        {
            logTechnicalException(technicalException, context);
        }
        catch (Exception loggingException)
        {
            TryConsoleFallback(
                "technical exception logging",
                technicalException.GetType().FullName,
                loggingException.GetType().FullName);
        }
    }

    /// <summary>
    /// Runs an async auxiliary step without letting its failure escape.
    /// </summary>
    public static async System.Threading.Tasks.Task TryRunAsync(
        Func<System.Threading.Tasks.Task> stepAsync,
        string stepName,
        Action<string> logAuxiliaryFailure = null)
    {
        if (stepAsync == null)
            return;

        try
        {
            await stepAsync();
        }
        catch (Exception auxiliaryException)
        {
            string message = "[ServerLifecycle] " + stepName + " failed. Error type: "
                + auxiliaryException.GetType().FullName;

            if (logAuxiliaryFailure != null)
            {
                try
                {
                    logAuxiliaryFailure(message);
                    return;
                }
                catch (Exception loggingException)
                {
                    TryConsoleFallback(stepName, auxiliaryException.GetType().FullName, loggingException.GetType().FullName);
                    return;
                }
            }

            TryConsoleFallback(stepName, auxiliaryException.GetType().FullName);
        }
    }

    private static void TryConsoleFallback(string stepName, params string[] errorTypes)
    {
        try
        {
            Console.Error.WriteLine(
                "[ServerLifecycle] Auxiliary step failed: {0}. Error type(s): {1}",
                stepName,
                string.Join(", ", errorTypes));
        }
        catch
        {
        }
    }
}
