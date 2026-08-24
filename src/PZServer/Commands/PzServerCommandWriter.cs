using System;
using System.Diagnostics;
using System.IO;

/// <summary>
/// Serialized, testable PZ stdin command writer.
/// </summary>
public interface IPzServerCommandWriter
{
    PzServerCommandResult WriteFormattedCommand(string operation, string formattedCommandLine);

    PzServerCommandResult WriteAddUser(string username, string password);
}

/// <summary>
/// Production PZ command writer with process availability checks and serialized writes.
/// </summary>
public sealed class PzServerCommandWriter : IPzServerCommandWriter
{
    private static readonly object WriteLock = new object();
    private static IPzServerCommandWriter current = new PzServerCommandWriter();

    private readonly Func<Process> serverProcessProvider;
    private readonly Action<string> writeLine;
    private readonly Action flush;

    /// <summary>
    /// Active writer used by ServerUtility.Commands.
    /// </summary>
    public static IPzServerCommandWriter Current
    {
        get => current;
        set => current = value ?? new PzServerCommandWriter();
    }

    /// <summary>
    /// Creates a writer with optional injected process and stdin collaborators.
    /// </summary>
    /// <param name="serverProcessProvider">Returns the active PZ server process.</param>
    /// <param name="writeLine">Optional serialized write delegate for tests.</param>
    /// <param name="flush">Optional flush delegate paired with writeLine.</param>
    public PzServerCommandWriter(
        Func<Process> serverProcessProvider = null,
        Action<string> writeLine = null,
        Action flush = null)
    {
        if ((writeLine == null) != (flush == null))
        {
            throw new ArgumentException(
                "writeLine and flush must be injected together or not at all.",
                writeLine == null ? nameof(writeLine) : nameof(flush));
        }

        this.serverProcessProvider = serverProcessProvider ?? (() => ServerUtility.ServerProcess);
        this.writeLine = writeLine;
        this.flush = flush;
    }

    /// <inheritdoc />
    public PzServerCommandResult WriteAddUser(string username, string password)
    {
        if (!PzCommandInputValidator.IsValidQuotedParameter(username)
            || !PzCommandInputValidator.IsValidQuotedParameter(password))
        {
            return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);
        }

        string commandLine = string.Format("adduser \"{0}\" \"{1}\"", username, password);
        return WriteFormattedCommand("pz.add_user", commandLine);
    }

    /// <inheritdoc />
    public PzServerCommandResult WriteFormattedCommand(string operation, string formattedCommandLine)
    {
        if (string.IsNullOrWhiteSpace(formattedCommandLine))
            return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

        if (PzCommandInputValidator.ContainsControlCharacters(formattedCommandLine))
            return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

        try
        {
            lock (WriteLock)
            {
                if (writeLine != null)
                {
                    try
                    {
                        writeLine(formattedCommandLine);
                        flush();
                    }
                    catch (Exception ex)
                    {
                        return new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, ex);
                    }
                }
                else
                {
                    Process process;
                    try
                    {
                        process = serverProcessProvider();
                    }
                    catch (Exception ex)
                    {
                        return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure, ex);
                    }

                    if (process == null)
                        return new PzServerCommandResult(PzServerCommandOutcome.ServerNotRunning);

                    bool hasExited;
                    try
                    {
                        hasExited = process.HasExited;
                    }
                    catch (Exception ex)
                    {
                        return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure, ex);
                    }

                    if (hasExited)
                        return new PzServerCommandResult(PzServerCommandOutcome.ServerNotRunning);

                    if (process.StandardInput == null)
                        return new PzServerCommandResult(PzServerCommandOutcome.ServerNotRunning);

                    try
                    {
                        process.StandardInput.WriteLine(formattedCommandLine);
                        process.StandardInput.Flush();
                    }
                    catch (Exception ex)
                    {
                        return new PzServerCommandResult(PzServerCommandOutcome.WriteFailed, ex);
                    }
                }
            }

            return new PzServerCommandResult(PzServerCommandOutcome.Succeeded);
        }
        catch (Exception ex)
        {
            return new PzServerCommandResult(PzServerCommandOutcome.UnexpectedFailure, ex);
        }
    }
}
