using System;
using System.Collections.Generic;
using System.Linq;
using Settings;
using BotSettings = Settings.BotSettings;

/// <summary>
/// Coordinates startup preflight validation without Discord or PZ server dependencies.
/// </summary>
public sealed class StartupPreflightCoordinator
{
    private readonly BotSettingsLoader settingsLoader;
    private readonly BotSettingsValidator settingsValidator;
    private readonly LocalizationStartupValidator localizationValidator;
    private readonly TokenStartupValidator tokenValidator;
    private readonly ServerBatValidator serverBatValidator;
    private readonly bool validateServerBat;

    public StartupPreflightCoordinator(
        BotSettingsLoader settingsLoader,
        BotSettingsValidator settingsValidator,
        LocalizationStartupValidator localizationValidator,
        TokenStartupValidator tokenValidator,
        ServerBatValidator serverBatValidator,
        bool validateServerBat = true)
    {
        this.settingsLoader = settingsLoader ?? throw new ArgumentNullException(nameof(settingsLoader));
        this.settingsValidator = settingsValidator ?? throw new ArgumentNullException(nameof(settingsValidator));
        this.localizationValidator = localizationValidator ?? throw new ArgumentNullException(nameof(localizationValidator));
        this.tokenValidator = tokenValidator ?? throw new ArgumentNullException(nameof(tokenValidator));
        this.serverBatValidator = serverBatValidator ?? throw new ArgumentNullException(nameof(serverBatValidator));
        this.validateServerBat = validateServerBat;
    }

    /// <summary>
    /// Runs the ordered preflight pipeline and returns a typed result.
    /// </summary>
    public StartupPreflightResult Run(StartupPreflightOptions options)
    {
        List<StartupDiagnostic> diagnostics = new List<StartupDiagnostic>();

        BotSettingsLoadResult loadResult = settingsLoader.Load(options.SettingsFilePath);
        if (loadResult.IsFatal)
        {
            diagnostics.Add(loadResult.FatalDiagnostic);
            return Fatal(diagnostics, loadResult.FatalExitCode.Value);
        }

        BotSettings settings = loadResult.Settings;
        bool setupRequired = loadResult.CreatedDefaults || settingsValidator.RequiresSetup(settings);

        LocalizationValidationResult localizationResult = localizationValidator.ValidateSelectedLocalization(
            settings,
            options.LocalizationDirectory);
        if (!localizationResult.IsValid)
        {
            diagnostics.Add(localizationResult.Diagnostic);
            return Fatal(diagnostics, StartupExitCode.LocalizationInvalid);
        }

        TokenStartupValidationResult tokenResult = tokenValidator.Validate();
        if (!tokenResult.IsSuccess)
        {
            diagnostics.Add(tokenResult.FatalDiagnostic);
            return Fatal(diagnostics, StartupExitCode.TokenMissingOrUnreadable);
        }

        string resolvedBasePath = null;
        if (validateServerBat)
        {
            ServerBatValidationResult batResult = serverBatValidator.Validate(options.ServerBatPath);
            diagnostics.AddRange(batResult.Diagnostics);
            if (!batResult.IsValid)
                return Fatal(diagnostics, StartupExitCode.EnvironmentInvalid);

            resolvedBasePath = batResult.ResolvedBasePath;
        }

        diagnostics.AddRange(settingsValidator.Validate(settings));
        if (diagnostics.Any(d => d.Severity == StartupDiagnosticSeverity.Error))
            return Fatal(diagnostics, StartupExitCode.ConfigurationFatal);

        if (setupRequired)
        {
            return BuildResult(
                StartupPreflightState.SetupRequired,
                null,
                diagnostics,
                settings,
                tokenResult.Token,
                resolvedBasePath,
                loadResult.CreatedDefaults,
                localizationResult);
        }

        return BuildResult(
            StartupPreflightState.Valid,
            null,
            diagnostics,
            settings,
            tokenResult.Token,
            resolvedBasePath,
            loadResult.CreatedDefaults,
            localizationResult);
    }

    private static StartupPreflightResult Fatal(List<StartupDiagnostic> diagnostics, StartupExitCode exitCode)
    {
        return new StartupPreflightResult(
            StartupPreflightState.Fatal,
            exitCode,
            diagnostics,
            null,
            null,
            null,
            false,
            null,
            null);
    }

    private static StartupPreflightResult BuildResult(
        StartupPreflightState state,
        StartupExitCode? exitCode,
        List<StartupDiagnostic> diagnostics,
        BotSettings settings,
        string token,
        string resolvedBasePath,
        bool settingsFileCreated,
        LocalizationValidationResult localizationResult)
    {
        return new StartupPreflightResult(
            state,
            exitCode,
            diagnostics,
            settings,
            token,
            resolvedBasePath,
            settingsFileCreated,
            localizationResult.LocalizationDirectory,
            localizationResult.ValidatedLocalizationFilePath);
    }
}

/// <summary>
/// File paths and flags used by startup preflight.
/// </summary>
public sealed class StartupPreflightOptions
{
    public string SettingsFilePath { get; set; } = BotSettings.SettingsFile;

    public string ServerBatPath { get; set; } = ".\\server.bat";

    public string LocalizationDirectory { get; set; } = Localization.LocalizationPath;
}
