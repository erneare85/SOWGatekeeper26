using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Injectable filesystem boundary for snapshot backup and restore safety checks.
/// </summary>
public interface IServerSnapshotFileSystem
{
    /// <summary>
    /// Returns attributes for an existing path or throws when unavailable.
    /// </summary>
    FileAttributes GetRequiredAttributes(string path);

    /// <summary>
    /// Returns true when the path is a reparse point.
    /// </summary>
    bool IsReparsePoint(string path);

    /// <summary>
    /// Throws when the path is missing or is a reparse point.
    /// </summary>
    void EnsureAccessibleNotReparse(string path, bool requireDirectory);

    /// <summary>
    /// Enumerates files under a root without following reparse-point directories.
    /// </summary>
    IEnumerable<string> EnumerateFilesWithoutReparseFollow(string rootDirectory);

    /// <summary>
    /// Reserves a unique path that does not exist yet.
    /// </summary>
    string ReserveUniquePath(string parentDirectory, string prefix);

    /// <summary>
    /// Validates restore target roots are disjoint and outside protected areas.
    /// </summary>
    void ValidateRestoreTargetLayout(
        IReadOnlyDictionary<string, string> targetRoots,
        string stagingRoot,
        IReadOnlyCollection<string> protectedPaths);

    /// <summary>
    /// Inspects existing segments from the volume root up to the configured backup directory without requiring the leaf to exist.
    /// </summary>
    void EnsureBackupDirectoryPathAccessible(string backupDirectoryPath);

    /// <summary>
    /// Validates that the backup directory leaf exists and is safe for publication or retention mutations.
    /// </summary>
    void EnsureBackupDirectoryLeafAccessible(string backupDirectoryPath);
}

/// <summary>
/// Production filesystem implementation using explicit directory walks and attribute checks.
/// </summary>
public class SystemServerSnapshotFileSystem : IServerSnapshotFileSystem
{
    /// <summary>
    /// Shared production filesystem collaborator.
    /// </summary>
    public static SystemServerSnapshotFileSystem Production { get; } = new SystemServerSnapshotFileSystem();

    public FileAttributes GetRequiredAttributes(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        FileAttributes attributes = File.GetAttributes(path);
        return attributes;
    }

    public bool IsReparsePoint(string path)
    {
        return (GetRequiredAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    public virtual void EnsureAccessibleNotReparse(string path, bool requireDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        string fullPath = Path.GetFullPath(path);
        InspectExistingPathChain(fullPath);

        if (requireDirectory)
        {
            if (!Directory.Exists(fullPath))
                throw new FileNotFoundException("Required directory path was not found.");
        }
        else if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            throw new FileNotFoundException("Required path was not found.");
        }

        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            InspectSegment(fullPath, requireDirectory);
    }

    /// <summary>
    /// Inspects the configured backup directory chain without creating the leaf or requiring it to exist.
    /// </summary>
    public virtual void EnsureBackupDirectoryPathAccessible(string backupDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(backupDirectoryPath))
            throw new ArgumentException("Backup directory path is required.", nameof(backupDirectoryPath));

        InspectExistingPathChain(Path.GetFullPath(backupDirectoryPath));
    }

    /// <summary>
    /// Validates the backup directory leaf before any publish or retention mutation.
    /// </summary>
    public virtual void EnsureBackupDirectoryLeafAccessible(string backupDirectoryPath)
    {
        EnsureAccessibleNotReparse(backupDirectoryPath, requireDirectory: true);
    }

    private void InspectExistingPathChain(string fullPath)
    {
        string root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("Path root could not be resolved.");

        string normalizedRoot = Path.GetFullPath(root);
        if (Directory.Exists(normalizedRoot))
            InspectSegment(normalizedRoot, requireDirectory: true);

        string relative = fullPath.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(relative))
            return;

        string current = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string segment in relative.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.GetFullPath(Path.Combine(current + Path.DirectorySeparatorChar, segment));
            if (!Directory.Exists(current) && !File.Exists(current))
                break;

            InspectSegment(current, Directory.Exists(current));
        }
    }

    protected virtual void InspectSegment(string path, bool requireDirectory)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse points are not supported.");

        if (requireDirectory && (attributes & FileAttributes.Directory) == 0)
            throw new InvalidOperationException("Expected a directory path.");
    }

    public IEnumerable<string> EnumerateFilesWithoutReparseFollow(string rootDirectory)
    {
        EnsureAccessibleNotReparse(rootDirectory, requireDirectory: true);

        Stack<string> pendingDirectories = new Stack<string>();
        pendingDirectories.Push(Path.GetFullPath(rootDirectory));

        while (pendingDirectories.Count > 0)
        {
            string currentDirectory = pendingDirectories.Pop();
            EnsureAccessibleNotReparse(currentDirectory, requireDirectory: true);

            foreach (string filePath in Directory.EnumerateFiles(currentDirectory))
            {
                EnsureAccessibleNotReparse(filePath, requireDirectory: false);
                yield return filePath;
            }

            foreach (string childDirectory in Directory.EnumerateDirectories(currentDirectory))
            {
                EnsureAccessibleNotReparse(childDirectory, requireDirectory: true);
                pendingDirectories.Push(childDirectory);
            }
        }
    }

    public string ReserveUniquePath(string parentDirectory, string prefix)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
            throw new ArgumentException("Parent directory is required.", nameof(parentDirectory));

        Directory.CreateDirectory(parentDirectory);
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            string candidate = Path.Combine(parentDirectory, prefix + Guid.NewGuid().ToString("N"));
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }

        throw new IOException("Unable to reserve a unique path.");
    }

    public void ValidateRestoreTargetLayout(
        IReadOnlyDictionary<string, string> targetRoots,
        string stagingRoot,
        IReadOnlyCollection<string> protectedPaths)
    {
        if (targetRoots == null)
            throw new ArgumentNullException(nameof(targetRoots));

        List<string> normalizedTargets = new List<string>();
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            if (!targetRoots.TryGetValue(logicalRoot, out string targetDirectory)
                || string.IsNullOrWhiteSpace(targetDirectory))
            {
                throw new DirectoryNotFoundException("Restore target root is missing: " + logicalRoot);
            }

            string normalizedTarget = Path.GetFullPath(targetDirectory);
            EnsureAccessibleNotReparse(Path.GetDirectoryName(normalizedTarget) ?? normalizedTarget, requireDirectory: true);
            EnsureNotProtected(normalizedTarget, protectedPaths);
            EnsureNotUnderProtected(normalizedTarget, stagingRoot);
            normalizedTargets.Add(normalizedTarget);
        }

        for (int i = 0; i < normalizedTargets.Count; i++)
        {
            for (int j = i + 1; j < normalizedTargets.Count; j++)
            {
                if (IsSameOrAncestor(normalizedTargets[i], normalizedTargets[j])
                    || IsSameOrAncestor(normalizedTargets[j], normalizedTargets[i]))
                {
                    throw new InvalidOperationException("Restore target roots must be disjoint.");
                }
            }
        }
    }

    private static void EnsureNotProtected(string path, IReadOnlyCollection<string> protectedPaths)
    {
        if (protectedPaths == null)
            return;

        foreach (string protectedPath in protectedPaths)
        {
            if (string.IsNullOrWhiteSpace(protectedPath))
                continue;

            string normalizedProtected = Path.GetFullPath(protectedPath);
            if (IsSameOrAncestor(normalizedProtected, path) || IsSameOrAncestor(path, normalizedProtected))
                throw new InvalidOperationException("Restore target overlaps a protected path.");
        }
    }

    private static void EnsureNotUnderProtected(string targetPath, string stagingRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingRoot))
            return;

        string normalizedStaging = Path.GetFullPath(stagingRoot);
        if (IsSameOrAncestor(normalizedStaging, targetPath))
            throw new InvalidOperationException("Restore target overlaps staging.");
    }

    private static bool IsSameOrAncestor(string ancestorCandidate, string descendantCandidate)
    {
        string normalizedAncestor = Path.GetFullPath(ancestorCandidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedDescendant = Path.GetFullPath(descendantCandidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normalizedAncestor, normalizedDescendant, StringComparison.OrdinalIgnoreCase))
            return true;

        string prefix = normalizedAncestor + Path.DirectorySeparatorChar;
        return normalizedDescendant.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
