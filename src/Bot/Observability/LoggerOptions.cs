using System;
using System.Text;

/// <summary>
/// Immutable logger runtime configuration snapshot.
/// </summary>
public sealed class LoggerRuntimeSnapshot
{
    public const long DefaultMaxFileBytes = 5L * 1024L * 1024L;
    public const int DefaultMaxRetainedFiles = 5;
    public const long MinimumMaxFileBytes = 4096L;
    public const int MinimumMaxRetainedFiles = 1;
    public const int MaximumMaxRetainedFiles = 100;

    private LoggerRuntimeSnapshot(long maxFileBytes, int maxRetainedFiles, Encoding encoding)
    {
        MaxFileBytes = maxFileBytes;
        MaxRetainedFiles = maxRetainedFiles;
        Encoding = encoding ?? CreateProductionUtf8Encoding();
    }

    public long MaxFileBytes { get; }

    public int MaxRetainedFiles { get; }

    public Encoding Encoding { get; }

    /// <summary>
    /// Creates production-safe defaults.
    /// </summary>
    public static LoggerRuntimeSnapshot CreateDefault()
    {
        return new LoggerRuntimeSnapshot(DefaultMaxFileBytes, DefaultMaxRetainedFiles, CreateProductionUtf8Encoding());
    }

    /// <summary>
    /// Returns a new snapshot with validated rotation settings.
    /// </summary>
    public LoggerRuntimeSnapshot WithRotation(long maxFileBytes, int maxRetainedFiles)
    {
        if (maxFileBytes < MinimumMaxFileBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "Max log file size must be at least 4096 bytes.");

        if (maxRetainedFiles < MinimumMaxRetainedFiles || maxRetainedFiles > MaximumMaxRetainedFiles)
            throw new ArgumentOutOfRangeException(nameof(maxRetainedFiles), "Retained log file count must be between 1 and 100.");

        return new LoggerRuntimeSnapshot(maxFileBytes, maxRetainedFiles, Encoding);
    }

    /// <summary>
    /// Creates a strict UTF-8 encoding instance isolated from shared encoder state.
    /// </summary>
    private static UTF8Encoding CreateProductionUtf8Encoding()
    {
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    }
}

/// <summary>
/// Backward-compatible alias for logger configuration snapshots.
/// </summary>
public sealed class LoggerOptions
{
    private readonly LoggerRuntimeSnapshot snapshot;

    internal static LoggerOptions FromSnapshot(LoggerRuntimeSnapshot snapshot)
    {
        return new LoggerOptions(snapshot);
    }

    private LoggerOptions(LoggerRuntimeSnapshot snapshot)
    {
        this.snapshot = snapshot;
    }

    public long MaxFileBytes => snapshot.MaxFileBytes;

    public int MaxRetainedFiles => snapshot.MaxRetainedFiles;

    public Encoding Encoding => snapshot.Encoding;

    public static LoggerOptions CreateDefault()
    {
        return new LoggerOptions(LoggerRuntimeSnapshot.CreateDefault());
    }

    /// <summary>
    /// Returns a new options wrapper with validated rotation settings.
    /// </summary>
    public LoggerOptions Configure(long maxFileBytes, int maxRetainedFiles)
    {
        return new LoggerOptions(snapshot.WithRotation(maxFileBytes, maxRetainedFiles));
    }

    internal LoggerRuntimeSnapshot ToSnapshot()
    {
        return snapshot;
    }
}
