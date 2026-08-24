using System.Collections.Generic;
using Settings;

/// <summary>
/// Result of startup preflight validation.
/// </summary>
public sealed class StartupPreflightResult
{
    public StartupPreflightResult(
        StartupPreflightState state,
        StartupExitCode? exitCode,
        IReadOnlyList<StartupDiagnostic> diagnostics,
        BotSettings settings,
        string resolvedToken,
        string resolvedBasePath,
        bool settingsFileCreated,
        string localizationDirectory,
        string validatedLocalizationFilePath)
    {
        State = state;
        ExitCode = exitCode;
        Diagnostics = diagnostics ?? new StartupDiagnostic[0];
        Settings = settings;
        ResolvedToken = resolvedToken;
        ResolvedBasePath = resolvedBasePath;
        SettingsFileCreated = settingsFileCreated;
        LocalizationDirectory = localizationDirectory;
        ValidatedLocalizationFilePath = validatedLocalizationFilePath;
    }

    public StartupPreflightState State { get; }

    public StartupExitCode? ExitCode { get; }

    public IReadOnlyList<StartupDiagnostic> Diagnostics { get; }

    public BotSettings Settings { get; }

    /// <summary>Resolved Discord token kept out of diagnostics.</summary>
    public string ResolvedToken { get; }

    public string ResolvedBasePath { get; }

    public bool SettingsFileCreated { get; }

    public string LocalizationDirectory { get; }

    public string ValidatedLocalizationFilePath { get; }
}
