using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

/// <summary>
/// Thread-safe append-only logger core with rotation and sanitization.
/// </summary>
internal static class LoggerCore
{
    private static readonly object WriteGate = new object();
    private static LoggerRuntimeSnapshot snapshot = LoggerRuntimeSnapshot.CreateDefault();
    private static Func<DateTimeOffset> clock = () => DateTimeOffset.Now;

    internal static LoggerRuntimeSnapshot Snapshot
    {
        get
        {
            lock (WriteGate)
                return snapshot;
        }
    }

    /// <summary>
    /// Backward-compatible options accessor.
    /// </summary>
    internal static LoggerOptions Options
    {
        get
        {
            lock (WriteGate)
                return LoggerOptions.FromSnapshot(snapshot);
        }
    }

    /// <summary>
    /// Replaces logger configuration atomically for tests or configuration.
    /// </summary>
    internal static void Configure(LoggerOptions newOptions, Func<DateTimeOffset> newClock = null)
    {
        if (newOptions == null)
            throw new ArgumentNullException(nameof(newOptions));

        lock (WriteGate)
        {
            snapshot = newOptions.ToSnapshot();
            if (newClock != null)
                clock = newClock;
            TryPruneConfiguredLogFamily();
        }
    }

    /// <summary>
    /// Replaces logger snapshot atomically.
    /// </summary>
    internal static void ConfigureSnapshot(LoggerRuntimeSnapshot newSnapshot, Func<DateTimeOffset> newClock = null)
    {
        if (newSnapshot == null)
            throw new ArgumentNullException(nameof(newSnapshot));

        lock (WriteGate)
        {
            snapshot = newSnapshot;
            if (newClock != null)
                clock = newClock;
            TryPruneConfiguredLogFamily();
        }
    }

    /// <summary>
    /// Restores production defaults.
    /// </summary>
    internal static void ResetForTests()
    {
        lock (WriteGate)
        {
            snapshot = LoggerRuntimeSnapshot.CreateDefault();
            clock = () => DateTimeOffset.Now;
        }
    }

    /// <summary>
    /// Returns the current timestamp from the injected clock.
    /// </summary>
    internal static DateTimeOffset GetCurrentTimestamp()
    {
        lock (WriteGate)
            return clock();
    }

    /// <summary>
    /// Appends a sanitized text line using the active log file path.
    /// </summary>
    internal static void AppendTextLine(string logFilePath, string text, params string[] knownSecrets)
    {
        lock (WriteGate)
        {
            LoggerRuntimeSnapshot activeSnapshot = snapshot;
            DateTimeOffset timestamp = clock();
            string sanitized = SecretSanitizer.RedactKnownSecrets(text ?? string.Empty, knownSecrets);
            OperationCorrelationScope scope = OperationCorrelationContext.Current;
            if (scope != null)
                sanitized += " correlation_id=" + scope.CorrelationId;

            string line = string.Format(
                CultureInfo.InvariantCulture,
                "[{0}] {1}",
                timestamp.ToString("o", CultureInfo.InvariantCulture),
                sanitized);
            AppendBytesUnlocked(
                logFilePath,
                activeSnapshot.Encoding.GetBytes(line + Environment.NewLine),
                activeSnapshot);
        }
    }

    /// <summary>
    /// Appends a sanitized exception block.
    /// </summary>
    internal static void AppendException(string logFilePath, Exception ex, string additionalMessage, params string[] knownSecrets)
    {
        lock (WriteGate)
        {
            LoggerRuntimeSnapshot activeSnapshot = snapshot;
            DateTimeOffset timestamp = clock();
            string block = ExceptionLogFormatter.Format(ex, additionalMessage, knownSecrets, timestamp);
            OperationCorrelationScope scope = OperationCorrelationContext.Current;
            if (scope != null)
                block += "correlation_id=" + scope.CorrelationId + Environment.NewLine;

            AppendBytesUnlocked(logFilePath, activeSnapshot.Encoding.GetBytes(block), activeSnapshot);
        }
    }

    /// <summary>
    /// Appends one JSON line audit/event record.
    /// </summary>
    internal static void AppendJsonLine(string logFilePath, string jsonLine)
    {
        if (string.IsNullOrEmpty(jsonLine))
            return;

        lock (WriteGate)
        {
            LoggerRuntimeSnapshot activeSnapshot = snapshot;
            AppendBytesUnlocked(
                logFilePath,
                activeSnapshot.Encoding.GetBytes(jsonLine + Environment.NewLine),
                activeSnapshot);
        }
    }

    /// <summary>
    /// Single serialized append path with rotation and parent-directory creation.
    /// </summary>
    private static void AppendBytesUnlocked(string logFilePath, byte[] payload, LoggerRuntimeSnapshot activeSnapshot)
    {
        if (string.IsNullOrWhiteSpace(logFilePath))
            throw new ArgumentException("Log file path is required.", nameof(logFilePath));

        if (payload == null)
            payload = Array.Empty<byte>();

        string fullPath = Path.GetFullPath(logFilePath);
        string directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        LogFamilyRetention.PruneExcessArchives(fullPath, activeSnapshot.MaxRetainedFiles);
        PrepareActiveFileForNextRecord(fullPath, activeSnapshot);
        byte[] bytesToWrite = Utf8LogTruncation.Truncate(payload, activeSnapshot.MaxFileBytes, activeSnapshot.Encoding);
        RotateIfNeeded(fullPath, bytesToWrite.LongLength, activeSnapshot);
        LogFamilyRetention.PruneExcessArchives(fullPath, activeSnapshot.MaxRetainedFiles);
        using (FileStream stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            stream.Write(bytesToWrite, 0, bytesToWrite.Length);
    }

    /// <summary>
    /// Oversized single records are truncated with an explicit marker instead of rotating endlessly.
    /// </summary>
    internal static byte[] EnforceOversizedPolicy(byte[] payload, long maxFileBytes, Encoding encoding)
    {
        return Utf8LogTruncation.Truncate(payload, maxFileBytes, encoding);
    }

    /// <summary>
    /// Test hook that appends bytes through the production append path.
    /// </summary>
    internal static void AppendBytesForTests(string logFilePath, byte[] payload)
    {
        lock (WriteGate)
        {
            AppendBytesUnlocked(logFilePath, payload, snapshot);
        }
    }

    /// <summary>
    /// Ensures logical record separation without exceeding the active file byte limit.
    /// </summary>
    private static void PrepareActiveFileForNextRecord(string activeLogPath, LoggerRuntimeSnapshot activeSnapshot)
    {
        if (!File.Exists(activeLogPath))
            return;

        FileInfo info = new FileInfo(activeLogPath);
        if (info.Length == 0)
            return;

        if (ActiveFileEndsWithNewline(activeLogPath))
            return;

        byte[] newlineBytes = activeSnapshot.Encoding.GetBytes(Environment.NewLine);
        long fileLength = info.Length;
        long maxFileBytes = activeSnapshot.MaxFileBytes;

        // A full active file must rotate as-is; partial separators are never written.
        if (fileLength >= maxFileBytes || fileLength + newlineBytes.Length > maxFileBytes)
        {
            RotateActiveFile(activeLogPath, activeSnapshot);
            return;
        }

        using (FileStream stream = new FileStream(activeLogPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            stream.Write(newlineBytes, 0, newlineBytes.Length);
    }

    private static bool ActiveFileEndsWithNewline(string activeLogPath)
    {
        using (FileStream stream = new FileStream(activeLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.Seek(-1, SeekOrigin.End);
            return stream.ReadByte() == '\n';
        }
    }

    /// <summary>
    /// Rotates numbered files inside the log directory only.
    /// </summary>
    private static void RotateIfNeeded(string activeLogPath, long incomingBytes, LoggerRuntimeSnapshot activeOptions)
    {
        if (!File.Exists(activeLogPath))
            return;

        FileInfo info = new FileInfo(activeLogPath);
        if (info.Length + incomingBytes <= activeOptions.MaxFileBytes)
            return;

        RotateActiveFile(activeLogPath, activeOptions);
    }

    /// <summary>
    /// Moves the active log file into the numbered archive chain.
    /// </summary>
    private static void RotateActiveFile(string activeLogPath, LoggerRuntimeSnapshot activeOptions)
    {
        if (!File.Exists(activeLogPath))
            return;

        FileInfo info = new FileInfo(activeLogPath);
        if (info.Length == 0)
            return;

        string directory = info.DirectoryName;
        string fileName = info.Name;
        string rotatedPath = Path.Combine(directory, fileName + "." + activeOptions.MaxRetainedFiles.ToString(CultureInfo.InvariantCulture));
        if (File.Exists(rotatedPath))
            File.Delete(rotatedPath);

        for (int index = activeOptions.MaxRetainedFiles - 1; index >= 1; index--)
        {
            string source = Path.Combine(directory, fileName + "." + index.ToString(CultureInfo.InvariantCulture));
            string target = Path.Combine(directory, fileName + "." + (index + 1).ToString(CultureInfo.InvariantCulture));
            if (!File.Exists(source))
                continue;

            if (File.Exists(target))
                File.Delete(target);

            File.Move(source, target);
        }

        string firstArchive = Path.Combine(directory, fileName + ".1");
        if (File.Exists(firstArchive))
            File.Delete(firstArchive);

        File.Move(activeLogPath, firstArchive);
    }

    /// <summary>
    /// Returns rotated archive paths for tests.
    /// </summary>
    internal static IReadOnlyList<string> GetRotatedFiles(string logFilePath, LoggerOptions activeOptions)
    {
        return GetRotatedFiles(logFilePath, activeOptions.ToSnapshot());
    }

    /// <summary>
    /// Returns rotated archive paths for tests.
    /// </summary>
    internal static IReadOnlyList<string> GetRotatedFiles(string logFilePath, LoggerRuntimeSnapshot activeOptions)
    {
        string fullPath = Path.GetFullPath(logFilePath);
        string directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        List<string> files = new List<string>();
        for (int index = 1; index <= activeOptions.MaxRetainedFiles; index++)
        {
            string candidate = Path.Combine(directory, fileName + "." + index.ToString(CultureInfo.InvariantCulture));
            if (File.Exists(candidate))
                files.Add(candidate);
        }

        return files;
    }

    /// <summary>
    /// Discovers the active log file and numbered archives for retention verification.
    /// </summary>
    internal static IReadOnlyList<string> DiscoverLogFamilyFiles(string logFilePath, int maxSuffix = 100)
    {
        string fullPath = Path.GetFullPath(logFilePath);
        string directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        List<string> files = new List<string>();
        if (File.Exists(fullPath))
            files.Add(fullPath);

        foreach (int suffix in LogFamilyRetention.DiscoverArchiveSuffixes(fullPath, maxSuffix))
            files.Add(Path.Combine(directory, fileName + "." + suffix.ToString(CultureInfo.InvariantCulture)));

        return files;
    }

    private static void TryPruneConfiguredLogFamily()
    {
        if (string.IsNullOrWhiteSpace(Logger.LogFile))
            return;

        LogFamilyRetention.PruneExcessArchives(Logger.LogFile, snapshot.MaxRetainedFiles);
    }
}
