using System;
using System.IO;

/// <summary>
/// Resolves localization file paths within a confined directory.
/// </summary>
public static class LocalizationPathResolver
{
    /// <summary>
    /// Resolves a safe localization file path or returns a diagnostic.
    /// </summary>
    public static LocalizationPathResolutionResult Resolve(string localizationDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return LocalizationPathResolutionResult.Failure(new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.file_missing",
                "LocalizationInfo.File",
                "The selected localization file name is empty."));
        }

        if (Path.IsPathRooted(fileName)
            || fileName.IndexOf(Path.DirectorySeparatorChar) >= 0
            || fileName.IndexOf(Path.AltDirectorySeparatorChar) >= 0
            || fileName.IndexOf("..", StringComparison.Ordinal) >= 0)
        {
            return LocalizationPathResolutionResult.Failure(new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.file_path_invalid",
                "LocalizationInfo.File",
                "Localization file name must be a simple file name without directory segments."));
        }

        string rootDirectory = Path.GetFullPath(localizationDirectory ?? ".");
        Directory.CreateDirectory(rootDirectory);

        string candidatePath = Path.GetFullPath(Path.Combine(rootDirectory, fileName));
        if (!IsPathInsideRoot(rootDirectory, candidatePath))
        {
            return LocalizationPathResolutionResult.Failure(new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.file_path_escape",
                "LocalizationInfo.File",
                "Localization file path must stay inside the localization directory."));
        }

        return LocalizationPathResolutionResult.Success(candidatePath, rootDirectory);
    }

    private static bool IsPathInsideRoot(string rootDirectory, string candidatePath)
    {
        string normalizedRoot = EnsureTrailingSeparator(Path.GetFullPath(rootDirectory));
        string normalizedCandidate = Path.GetFullPath(candidatePath);
        return normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (!path.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            return path + Path.DirectorySeparatorChar;

        return path;
    }
}

/// <summary>
/// Result of resolving a localization file path.
/// </summary>
public sealed class LocalizationPathResolutionResult
{
    private LocalizationPathResolutionResult(bool isSuccess, string validatedFilePath, string localizationDirectory, StartupDiagnostic diagnostic)
    {
        IsSuccess = isSuccess;
        ValidatedFilePath = validatedFilePath;
        LocalizationDirectory = localizationDirectory;
        Diagnostic = diagnostic;
    }

    public bool IsSuccess { get; }

    public string ValidatedFilePath { get; }

    public string LocalizationDirectory { get; }

    public StartupDiagnostic Diagnostic { get; }

    public static LocalizationPathResolutionResult Success(string validatedFilePath, string localizationDirectory)
    {
        return new LocalizationPathResolutionResult(true, validatedFilePath, localizationDirectory, null);
    }

    public static LocalizationPathResolutionResult Failure(StartupDiagnostic diagnostic)
    {
        return new LocalizationPathResolutionResult(false, null, null, diagnostic);
    }
}
