using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Inspects localization files for unsafe reparse points and similar filesystem escapes.
/// </summary>
public interface ILocalizationFileInspector
{
    /// <summary>
    /// Returns true when the file is a safe regular file inside the allowed directory.
    /// </summary>
    bool IsSafeReadableFile(string localizationRootDirectory, string candidatePath, out StartupDiagnostic diagnostic);
}

/// <summary>
/// Production localization file inspector for Windows/.NET.
/// </summary>
public sealed class LocalizationFileInspector : ILocalizationFileInspector
{
    private readonly Func<string, FileAttributes> getAttributes;

    public LocalizationFileInspector(Func<string, FileAttributes> getAttributes = null)
    {
        this.getAttributes = getAttributes ?? File.GetAttributes;
    }

    /// <inheritdoc />
    public bool IsSafeReadableFile(string localizationRootDirectory, string candidatePath, out StartupDiagnostic diagnostic)
    {
        diagnostic = null;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            diagnostic = Failure("localization.file_missing", "LocalizationInfo.File", "The selected localization file path is empty.");
            return false;
        }

        if (!File.Exists(candidatePath))
        {
            diagnostic = Failure("localization.file_not_found", "LocalizationInfo.File", "The selected localization file was not found.");
            return false;
        }

        try
        {
            string normalizedRoot = Path.GetFullPath(localizationRootDirectory ?? ".");
            if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                normalizedRoot += Path.DirectorySeparatorChar;

            string normalizedCandidate = Path.GetFullPath(candidatePath);
            if (!normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                diagnostic = Failure(
                    "localization.file_path_escape",
                    "LocalizationInfo.File",
                    "The selected localization file must stay inside the localization directory.");
                return false;
            }

            List<string> chain = BuildLocalizationChain(normalizedRoot.TrimEnd(Path.DirectorySeparatorChar), normalizedCandidate);
            for (int index = 0; index < chain.Count; index++)
            {
                bool isFile = index == chain.Count - 1;
                bool isRoot = index == 0;
                if (!TryInspectSegment(chain[index], isFile, isRoot, out diagnostic))
                    return false;
            }
        }
        catch (Exception ex)
        {
            diagnostic = new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.file_inspection_failed",
                "LocalizationInfo.File",
                "The selected localization file could not be inspected safely.",
                ex);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Builds the ordered physical chain from localization root to candidate file.
    /// </summary>
    private static List<string> BuildLocalizationChain(string normalizedRoot, string normalizedCandidate)
    {
        List<string> chain = new List<string> { normalizedRoot };
        string parentDirectory = Path.GetDirectoryName(normalizedCandidate);
        if (!string.IsNullOrEmpty(parentDirectory))
        {
            List<string> intermediateDirectories = new List<string>();
            string current = parentDirectory;
            while (!string.IsNullOrEmpty(current)
                && !current.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                && current.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                intermediateDirectories.Add(current);
                DirectoryInfo parent = Directory.GetParent(current);
                if (parent == null)
                    break;

                current = parent.FullName;
            }

            intermediateDirectories.Reverse();
            chain.AddRange(intermediateDirectories);
        }

        chain.Add(normalizedCandidate);
        return chain;
    }

    /// <summary>
    /// Rejects reparse points/symlinks and inspection failures for one chain segment.
    /// </summary>
    private bool TryInspectSegment(string segmentPath, bool isFile, bool isRoot, out StartupDiagnostic diagnostic)
    {
        diagnostic = null;
        try
        {
            FileAttributes attributes = getAttributes(segmentPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                string code = isFile
                    ? "localization.reparse_point"
                    : isRoot
                        ? "localization.root_reparse_point"
                        : "localization.directory_reparse_point";

                diagnostic = Failure(
                    code,
                    "LocalizationInfo.File",
                    "The selected localization path cannot contain symlinks or reparse points.");
                return false;
            }
        }
        catch (Exception ex)
        {
            diagnostic = new StartupDiagnostic(
                StartupDiagnosticCategory.Localization,
                StartupDiagnosticSeverity.Error,
                "localization.file_inspection_failed",
                "LocalizationInfo.File",
                "The selected localization file could not be inspected safely.",
                ex);
            return false;
        }

        return true;
    }

    private static StartupDiagnostic Failure(string code, string field, string message)
    {
        return new StartupDiagnostic(
            StartupDiagnosticCategory.Localization,
            StartupDiagnosticSeverity.Error,
            code,
            field,
            message);
    }
}
