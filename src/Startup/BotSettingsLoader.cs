using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Settings;

/// <summary>
/// Loads bot settings from disk without applying operational side effects.
/// </summary>
public sealed class BotSettingsLoader
{
    /// <summary>
    /// Reads settings from the configured path and reports load diagnostics.
    /// </summary>
    public BotSettingsLoadResult Load(string settingsFilePath)
    {
        if (!File.Exists(settingsFilePath))
        {
            BotSettings defaults = new BotSettings();
            try
            {
                string directory = Path.GetDirectoryName(settingsFilePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(
                    settingsFilePath,
                    JsonConvert.SerializeObject(defaults, Formatting.Indented));
            }
            catch (Exception ex)
            {
                return BotSettingsLoadResult.Fatal(
                    new StartupDiagnostic(
                        StartupDiagnosticCategory.Settings,
                        StartupDiagnosticSeverity.Error,
                        "settings.create_failed",
                        "SettingsFile",
                        "Could not create the default settings file.",
                        ex),
                    StartupExitCode.ConfigurationFatal);
            }

            return BotSettingsLoadResult.FromCreatedDefaults(defaults);
        }

        string json;
        try
        {
            json = File.ReadAllText(settingsFilePath);
        }
        catch (Exception ex)
        {
            return BotSettingsLoadResult.Fatal(
                new StartupDiagnostic(
                    StartupDiagnosticCategory.Settings,
                    StartupDiagnosticSeverity.Error,
                    "settings.read_failed",
                    "SettingsFile",
                    "Could not read the settings file.",
                    ex),
                StartupExitCode.ConfigurationFatal);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return BotSettingsLoadResult.Fatal(
                new StartupDiagnostic(
                    StartupDiagnosticCategory.Settings,
                    StartupDiagnosticSeverity.Error,
                    "settings.empty",
                    "SettingsFile",
                    "The settings file is empty."),
                StartupExitCode.ConfigurationFatal);
        }

        BotSettings settings;
        try
        {
            settings = JsonConvert.DeserializeObject<BotSettings>(
                json,
                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
        }
        catch (JsonException ex)
        {
            return BotSettingsLoadResult.Fatal(
                new StartupDiagnostic(
                    StartupDiagnosticCategory.Settings,
                    StartupDiagnosticSeverity.Error,
                    "settings.json_malformed",
                    "SettingsFile",
                    "The settings file contains invalid JSON.",
                    ex),
                StartupExitCode.ConfigurationFatal);
        }

        if (settings == null)
        {
            return BotSettingsLoadResult.Fatal(
                new StartupDiagnostic(
                    StartupDiagnosticCategory.Settings,
                    StartupDiagnosticSeverity.Error,
                    "settings.null",
                    "SettingsFile",
                    "The settings file deserialized to null."),
                StartupExitCode.ConfigurationFatal);
        }

        return BotSettingsLoadResult.Success(settings);
    }
}

/// <summary>
/// Outcome of loading settings from disk.
/// </summary>
public sealed class BotSettingsLoadResult
{
    private BotSettingsLoadResult(
        bool isSuccess,
        bool isFatal,
        bool createdDefaults,
        BotSettings settings,
        StartupDiagnostic fatalDiagnostic,
        StartupExitCode? fatalExitCode)
    {
        IsSuccess = isSuccess;
        IsFatal = isFatal;
        CreatedDefaults = createdDefaults;
        Settings = settings;
        FatalDiagnostic = fatalDiagnostic;
        FatalExitCode = fatalExitCode;
    }

    public bool IsSuccess { get; }

    public bool IsFatal { get; }

    public bool CreatedDefaults { get; }

    public BotSettings Settings { get; }

    public StartupDiagnostic FatalDiagnostic { get; }

    public StartupExitCode? FatalExitCode { get; }

    public static BotSettingsLoadResult Success(BotSettings settings)
    {
        return new BotSettingsLoadResult(true, false, false, settings, null, null);
    }

    public static BotSettingsLoadResult FromCreatedDefaults(BotSettings settings)
    {
        return new BotSettingsLoadResult(true, false, true, settings, null, null);
    }

    public static BotSettingsLoadResult Fatal(StartupDiagnostic diagnostic, StartupExitCode exitCode)
    {
        return new BotSettingsLoadResult(false, true, false, null, diagnostic, exitCode);
    }
}
