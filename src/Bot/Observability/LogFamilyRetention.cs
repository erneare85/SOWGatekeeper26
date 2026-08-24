using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

/// <summary>
/// Discovers and prunes numbered log archives for one active file family.
/// </summary>
internal static class LogFamilyRetention
{
    /// <summary>
    /// Deletes archives whose numeric suffix exceeds the active retention limit.
    /// </summary>
    internal static void PruneExcessArchives(string activeLogPath, int maxRetainedFiles)
    {
        if (string.IsNullOrWhiteSpace(activeLogPath) || maxRetainedFiles < 1)
            return;

        string fullPath = Path.GetFullPath(activeLogPath);
        string directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
            return;

        string archivePrefix = fileName + ".";
        foreach (string candidatePath in Directory.GetFiles(directory))
        {
            string candidateName = Path.GetFileName(candidatePath);
            if (!candidateName.StartsWith(archivePrefix, StringComparison.Ordinal))
                continue;

            string suffix = candidateName.Substring(archivePrefix.Length);
            if (!TryParsePositiveArchiveSuffix(suffix, out int archiveNumber))
                continue;

            if (archiveNumber > maxRetainedFiles)
                File.Delete(candidatePath);
        }
    }

    /// <summary>
    /// Returns archive suffix numbers for the exact active-name.N family.
    /// </summary>
    internal static IReadOnlyList<int> DiscoverArchiveSuffixes(string activeLogPath, int maxScan = 100)
    {
        List<int> suffixes = new List<int>();
        if (string.IsNullOrWhiteSpace(activeLogPath))
            return suffixes;

        string fullPath = Path.GetFullPath(activeLogPath);
        string directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName))
            return suffixes;

        string archivePrefix = fileName + ".";
        foreach (string candidatePath in Directory.GetFiles(directory))
        {
            string candidateName = Path.GetFileName(candidatePath);
            if (!candidateName.StartsWith(archivePrefix, StringComparison.Ordinal))
                continue;

            string suffix = candidateName.Substring(archivePrefix.Length);
            if (!TryParsePositiveArchiveSuffix(suffix, out int archiveNumber))
                continue;

            if (archiveNumber <= maxScan)
                suffixes.Add(archiveNumber);
        }

        suffixes.Sort();
        return suffixes;
    }

    private static bool TryParsePositiveArchiveSuffix(string suffix, out int archiveNumber)
    {
        archiveNumber = 0;
        if (string.IsNullOrEmpty(suffix))
            return false;

        if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out archiveNumber))
            return false;

        return archiveNumber > 0;
    }
}
