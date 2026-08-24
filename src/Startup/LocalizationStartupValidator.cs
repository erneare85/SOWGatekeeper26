using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Settings;

/// <summary>
/// Validates selected localization before activation.
/// </summary>
public sealed class LocalizationStartupValidator
{
    private readonly ILocalizationFileInspector fileInspector;

    public LocalizationStartupValidator(ILocalizationFileInspector fileInspector = null)
    {
        this.fileInspector = fileInspector ?? new LocalizationFileInspector();
    }

    /// <summary>
    /// Validates the configured localization file when a custom localization is selected.
    /// </summary>
    public LocalizationValidationResult ValidateSelectedLocalization(BotSettings settings, string localizationDirectory)
    {
        if (settings?.LocalizationInfo == null)
            return LocalizationValidationResult.Default(localizationDirectory);

        LocalizationPathResolutionResult pathResult = LocalizationPathResolver.Resolve(
            localizationDirectory,
            settings.LocalizationInfo.File);
        if (!pathResult.IsSuccess)
            return LocalizationValidationResult.Failure(pathResult.Diagnostic);

        string localizationFile = pathResult.ValidatedFilePath;
        if (!fileInspector.IsSafeReadableFile(pathResult.LocalizationDirectory, localizationFile, out StartupDiagnostic inspectionDiagnostic))
            return LocalizationValidationResult.Failure(inspectionDiagnostic);

        try
        {
            string json = File.ReadAllText(localizationFile);
            if (string.IsNullOrWhiteSpace(json))
            {
                return LocalizationValidationResult.Failure(new StartupDiagnostic(
                    StartupDiagnosticCategory.Localization,
                    StartupDiagnosticSeverity.Error,
                    "localization.empty",
                    "LocalizationInfo.File",
                    "The selected localization file is empty."));
            }

            Dictionary<string, string> parsed = JObject.Parse(json).ToObject<Dictionary<string, string>>();
            if (parsed == null || parsed.Count == 0)
            {
                return LocalizationValidationResult.Failure(new StartupDiagnostic(
                    StartupDiagnosticCategory.Localization,
                    StartupDiagnosticSeverity.Error,
                    "localization.invalid_structure",
                    "LocalizationInfo.File",
                    "The selected localization file does not contain usable entries."));
            }
        }
        catch (Exception ex)
        {
            return LocalizationValidationResult.Failure(new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.invalid_json",
                "LocalizationInfo.File",
                "The selected localization file contains invalid JSON.",
                ex));
        }

        return LocalizationValidationResult.Success(pathResult.LocalizationDirectory, localizationFile);
    }
}

/// <summary>
/// Result of localization preflight validation.
/// </summary>
public sealed class LocalizationValidationResult
{
    private LocalizationValidationResult(
        bool isValid,
        string localizationDirectory,
        string validatedLocalizationFilePath,
        StartupDiagnostic diagnostic)
    {
        IsValid = isValid;
        LocalizationDirectory = localizationDirectory;
        ValidatedLocalizationFilePath = validatedLocalizationFilePath;
        Diagnostic = diagnostic;
    }

    public bool IsValid { get; }

    public string LocalizationDirectory { get; }

    public string ValidatedLocalizationFilePath { get; }

    public StartupDiagnostic Diagnostic { get; }

    public static LocalizationValidationResult Default(string localizationDirectory)
    {
        return new LocalizationValidationResult(true, localizationDirectory, null, null);
    }

    public static LocalizationValidationResult Success(string localizationDirectory, string validatedLocalizationFilePath)
    {
        return new LocalizationValidationResult(true, localizationDirectory, validatedLocalizationFilePath, null);
    }

    public static LocalizationValidationResult Failure(StartupDiagnostic diagnostic)
    {
        return new LocalizationValidationResult(false, null, null, diagnostic);
    }
}
