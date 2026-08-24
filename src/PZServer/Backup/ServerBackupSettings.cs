using System;
using System.IO;

/// <summary>
/// Persistible backup retention and directory settings with conservative defaults.
/// </summary>
public class ServerBackupSettings
{
    public const int DefaultRetentionCount = 5;
    public const int MinRetentionCount = 1;
    public const int MaxRetentionCount = 100;
    public const string DefaultBackupDirectory = ".\\server_backup";

    /// <summary>Number of published snapshots to retain after a successful publish.</summary>
    public int RetentionCount = DefaultRetentionCount;

    /// <summary>Optional override for the backup directory; empty uses the default.</summary>
    public string BackupDirectory = string.Empty;

    /// <summary>
    /// Applies conservative defaults only for missing or legacy-unset values at runtime.
    /// </summary>
    public void ApplyOperationalDefaults()
    {
        if (RetentionCount < MinRetentionCount || RetentionCount > MaxRetentionCount)
            RetentionCount = DefaultRetentionCount;
    }

    /// <summary>
    /// Returns true when the persisted retention count is within the supported range.
    /// </summary>
    public bool IsRetentionCountValid()
    {
        return RetentionCount >= MinRetentionCount && RetentionCount <= MaxRetentionCount;
    }

    /// <summary>
    /// Resolves the configured backup directory to an absolute, normalized path.
    /// </summary>
    public string GetNormalizedBackupDirectory()
    {
        return ResolveNormalizedBackupDirectoryPath(this);
    }

    /// <summary>
    /// Resolves and shape-validates the configured backup directory without inspecting the physical chain.
    /// </summary>
    public static string ResolveNormalizedBackupDirectoryPath(ServerBackupSettings settings)
    {
        if (settings == null)
            throw new ArgumentNullException(nameof(settings));

        string configured = string.IsNullOrWhiteSpace(settings.BackupDirectory)
            ? DefaultBackupDirectory
            : settings.BackupDirectory.Trim();

        string fullPath = Path.GetFullPath(configured);
        ValidateBackupDirectoryPathShape(fullPath);
        return fullPath;
    }

    /// <summary>
    /// Validates settings and throws when values are unusable at startup.
    /// </summary>
    public void ValidateOrThrow()
    {
        if (!IsRetentionCountValid())
        {
            throw new InvalidOperationException(
                "ServerBackupSettings.RetentionCount must be between "
                + MinRetentionCount
                + " and "
                + MaxRetentionCount
                + ".");
        }

        GetNormalizedBackupDirectory();
    }

    /// <summary>
    /// Validates backup directory path shape without inspecting the physical chain.
    /// </summary>
    public static void ValidateBackupDirectoryPathShape(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || ContainsInvalidPathCharacters(fullPath))
            throw new InvalidOperationException("ServerBackupSettings.BackupDirectory contains invalid path characters.");

        string root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("ServerBackupSettings.BackupDirectory could not be resolved.");

        string trimmedPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmedPath, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ServerBackupSettings.BackupDirectory cannot point to a volume root.");
    }

    /// <summary>
    /// Backward-compatible alias for path shape validation used at startup.
    /// </summary>
    public static void ValidateBackupDirectory(string fullPath)
    {
        ValidateBackupDirectoryPathShape(fullPath);
    }

    private static bool ContainsInvalidPathCharacters(string path)
    {
        return path.IndexOfAny(Path.GetInvalidPathChars()) >= 0;
    }
}

/// <summary>
/// Immutable backup settings captured once per operation to avoid runtime mutation races.
/// </summary>
public sealed class ServerBackupOperationSettings
{
    public int RetentionCount { get; }

    public ServerBackupValidatedDirectory BackupDirectory { get; }

    private ServerBackupOperationSettings(int retentionCount, ServerBackupValidatedDirectory backupDirectory)
    {
        RetentionCount = retentionCount;
        BackupDirectory = backupDirectory;
    }

    /// <summary>
    /// Captures operational settings without applying runtime defaults or acquiring coordination leases.
    /// </summary>
    public static bool TryCreate(
        ServerBackupSettings settings,
        IServerSnapshotFileSystem fileSystem,
        out ServerBackupOperationSettings snapshot,
        out Exception error)
    {
        snapshot = null;
        error = null;
        if (settings == null)
        {
            error = new InvalidOperationException("Backup settings are required.");
            return false;
        }

        if (fileSystem == null)
        {
            error = new ArgumentNullException(nameof(fileSystem));
            return false;
        }

        if (!settings.IsRetentionCountValid())
            return false;

        try
        {
            string backupDirectoryPath = ServerBackupSettings.ResolveNormalizedBackupDirectoryPath(settings);
            fileSystem.EnsureBackupDirectoryPathAccessible(backupDirectoryPath);
            snapshot = new ServerBackupOperationSettings(
                settings.RetentionCount,
                new ServerBackupValidatedDirectory(backupDirectoryPath));
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }
}

/// <summary>
/// Backup directory path validated for publication and retention mutations.
/// </summary>
public sealed class ServerBackupValidatedDirectory
{
    internal ServerBackupValidatedDirectory(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            throw new ArgumentException("Backup directory path is required.", nameof(fullPath));

        FullPath = Path.GetFullPath(fullPath);
    }

    public string FullPath { get; }
}
