using System;

/// <summary>
/// Validates Discord token availability without exposing secret values.
/// </summary>
public sealed class TokenStartupValidator
{
    private readonly DiscordTokenSource tokenSource;

    public TokenStartupValidator(DiscordTokenSource tokenSource)
    {
        this.tokenSource = tokenSource ?? throw new ArgumentNullException(nameof(tokenSource));
    }

    /// <summary>
    /// Resolves the token or returns a fatal diagnostic.
    /// </summary>
    public TokenStartupValidationResult Validate()
    {
        try
        {
            string token = tokenSource.Resolve();
            if (string.IsNullOrWhiteSpace(token))
            {
                return TokenStartupValidationResult.Fatal(new StartupDiagnostic(
                    StartupDiagnosticCategory.Token,
                    StartupDiagnosticSeverity.Error,
                    "token.missing",
                    "DiscordToken",
                    "Discord bot token is missing. Set EB_DISCORD_BOT_TOKEN or provide bot_token.txt."));
            }

            return TokenStartupValidationResult.Success(token);
        }
        catch (Exception ex)
        {
            return TokenStartupValidationResult.Fatal(new StartupDiagnostic(
                StartupDiagnosticCategory.Token,
                StartupDiagnosticSeverity.Error,
                "token.unreadable",
                "DiscordToken",
                "Discord bot token could not be read.",
                ex));
        }
    }
}

/// <summary>
/// Result of token startup validation.
/// </summary>
public sealed class TokenStartupValidationResult
{
    private TokenStartupValidationResult(bool isSuccess, string token, StartupDiagnostic fatalDiagnostic)
    {
        IsSuccess = isSuccess;
        Token = token;
        FatalDiagnostic = fatalDiagnostic;
    }

    public bool IsSuccess { get; }

    public string Token { get; }

    public StartupDiagnostic FatalDiagnostic { get; }

    public static TokenStartupValidationResult Success(string token)
    {
        return new TokenStartupValidationResult(true, token, null);
    }

    public static TokenStartupValidationResult Fatal(StartupDiagnostic diagnostic)
    {
        return new TokenStartupValidationResult(false, null, diagnostic);
    }
}
