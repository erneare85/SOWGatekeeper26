using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Validates archive entry paths to reject traversal, absolute paths and ambiguous Windows names.
/// </summary>
public static class ServerSnapshotPathRules
{
    public const string ManifestDirectoryName = "_manifest";
    public const string ManifestFileName = "snapshot-manifest.json";
    public const string CanonicalManifestRelativePath = ManifestDirectoryName + "/" + ManifestFileName;

    private static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Returns true when a relative archive path is the canonical manifest entry.
    /// </summary>
    public static bool IsCanonicalManifestPath(string relativePath)
    {
        return string.Equals(
            NormalizeRelativePath(relativePath),
            CanonicalManifestRelativePath,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when a relative archive path is safe to extract or publish.
    /// </summary>
    public static bool IsSafeRelativeArchivePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        if (Path.IsPathRooted(relativePath))
            return false;

        string normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (normalized.Length > ServerSnapshotManifest.MaxRelativePathLength)
            return false;

        if (normalized.StartsWith("../", StringComparison.Ordinal)
            || normalized.Equals("..", StringComparison.Ordinal)
            || normalized.Contains("/../", StringComparison.Ordinal))
        {
            return false;
        }

        if (normalized.IndexOf('\\') >= 0 || normalized.Contains("//", StringComparison.Ordinal))
            return false;

        string[] segments = normalized.Split(new[] { '/' }, StringSplitOptions.None);
        if (segments.Length == 0)
            return false;

        foreach (string segment in segments)
        {
            if (string.IsNullOrEmpty(segment) || segment == "." || segment == "..")
                return false;

            if (HasInvalidFileName(segment) || IsReservedDeviceName(segment))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true when any path segment uses a reserved Windows device name.
    /// </summary>
    public static bool IsReservedDeviceNameInPath(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        foreach (string segment in normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsReservedDeviceName(segment))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true when a data entry belongs to exactly one declared logical root.
    /// </summary>
    public static bool TryGetDataLogicalRoot(string relativePath, out string logicalRoot)
    {
        logicalRoot = null;
        string normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (normalized.StartsWith(ManifestDirectoryName + "/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, ManifestDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int separatorIndex = normalized.IndexOf('/');
        string candidate = separatorIndex >= 0 ? normalized.Substring(0, separatorIndex) : normalized;
        return ServerSnapshotLogicalRoots.TryGetCanonicalRoot(candidate, out logicalRoot);
    }

    /// <summary>
    /// Builds a normalized relative path using forward slashes and logical root prefixes.
    /// </summary>
    public static string CombineLogicalPath(string logicalRoot, string relativePathWithinRoot)
    {
        if (string.IsNullOrWhiteSpace(logicalRoot))
            throw new ArgumentException("Logical root is required.", nameof(logicalRoot));

        if (!ServerSnapshotLogicalRoots.TryGetCanonicalRoot(logicalRoot, out string canonicalRoot))
            throw new ArgumentException("Logical root is invalid.", nameof(logicalRoot));

        if (string.IsNullOrEmpty(relativePathWithinRoot))
            return canonicalRoot;

        string normalizedTail = relativePathWithinRoot.Replace('\\', '/').TrimStart('/');
        return string.IsNullOrEmpty(normalizedTail)
            ? canonicalRoot
            : canonicalRoot + "/" + normalizedTail;
    }

    /// <summary>
    /// Normalizes a relative archive path to forward-slash form without leading slashes.
    /// </summary>
    public static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return string.Empty;

        string replaced = relativePath.Replace('\\', '/').Trim();
        while (replaced.StartsWith("./", StringComparison.Ordinal))
            replaced = replaced.Substring(2);

        return replaced.TrimStart('/');
    }

    private static bool HasInvalidFileName(string segment)
    {
        if (segment.EndsWith(".", StringComparison.Ordinal)
            || segment.EndsWith(" ", StringComparison.Ordinal))
        {
            return true;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char ch in segment)
        {
            if (Array.IndexOf(invalid, ch) >= 0)
                return true;
        }

        return false;
    }

    private static bool IsReservedDeviceName(string segment)
    {
        string baseName = segment;
        int dotIndex = segment.IndexOf('.');
        if (dotIndex >= 0)
            baseName = segment.Substring(0, dotIndex);

        return ReservedDeviceNames.Contains(baseName);
    }
}
