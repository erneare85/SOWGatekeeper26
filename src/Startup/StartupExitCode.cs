/// <summary>
/// Stable process exit codes for validated startup.
/// </summary>
public enum StartupExitCode
{
    Success = 0,
    ConfigurationFatal = 1,
    EnvironmentInvalid = 2,
    TokenMissingOrUnreadable = 3,
    LocalizationInvalid = 4,
    DiscordAuthenticationFailed = 5,
    UnexpectedFailure = 6,
    DiscordReadyTimedOut = 7,
    DiscordChannelEnvironmentInvalid = 8
}
