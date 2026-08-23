using System;
using System.IO;

/// <summary>
/// Resolves the Discord bot token from configured sources without persisting secrets to disk.
/// </summary>
public sealed class DiscordTokenSource
{
    public const string EnvironmentVariableName = "EB_DISCORD_BOT_TOKEN";

    private readonly string tokenFilePath;
    private readonly Func<string, string> environmentVariableReader;
    private readonly Action<string> safeDiagnosticWriter;

    /// <summary>
    /// Creates a token source with an isolated file path and optional environment reader for testing.
    /// </summary>
    /// <param name="tokenFilePath">Path to the legacy token file fallback.</param>
    /// <param name="environmentVariableReader">Reads environment variables; defaults to <see cref="Environment.GetEnvironmentVariable(string)"/>.</param>
    /// <param name="safeDiagnosticWriter">Writes safe diagnostics when file read fails; defaults to <see cref="Logger.WriteLog(string)"/>.</param>
    public DiscordTokenSource(
        string tokenFilePath,
        Func<string, string> environmentVariableReader = null,
        Action<string> safeDiagnosticWriter = null)
    {
        this.tokenFilePath = tokenFilePath;
        this.environmentVariableReader = environmentVariableReader ?? Environment.GetEnvironmentVariable;
        this.safeDiagnosticWriter = safeDiagnosticWriter ?? (message => Logger.WriteLog(message));
    }

    /// <summary>
    /// Resolves the bot token using a fixed precedence:
    /// 1) non-empty <c>EB_DISCORD_BOT_TOKEN</c> environment variable (trimmed in memory only);
    /// 2) legacy <c>bot_token.txt</c> file contents (trimmed in memory only).
    /// </summary>
    public string Resolve()
    {
        string environmentToken = environmentVariableReader(EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(environmentToken))
            return environmentToken.Trim();

        if (!File.Exists(tokenFilePath))
            return null;

        try
        {
            string fileToken = File.ReadAllText(tokenFilePath);
            if (string.IsNullOrWhiteSpace(fileToken))
                return null;

            return fileToken.Trim();
        }
        catch (Exception ex)
        {
            safeDiagnosticWriter(
                string.Format(
                    "[DiscordTokenSource] Failed to read Discord bot token file. Error type: {0}",
                    ex.GetType().FullName));
            throw;
        }
    }
}
