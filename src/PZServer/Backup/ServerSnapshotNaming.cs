using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Parsed identity for a published snapshot archive file.
/// </summary>
public sealed class ServerSnapshotIdentity
{
    public string SnapshotId { get; set; }

    public string TimestampToken { get; set; }

    public DateTime TimestampUtc { get; set; }

    public int CollisionSuffix { get; set; }

    public string FileName { get; set; }
}

/// <summary>
/// Naming, discovery and family identification helpers for published snapshot archives.
/// </summary>
public static class ServerSnapshotNaming
{
    public const string PublishedPrefix = "sowgatekeeper-snapshot-";
    public const string PublishedExtension = ".zip";
    public const string IncompleteSuffix = ".incomplete";

    private static readonly Regex PublishedNameRegex = new Regex(
        "^"
        + Regex.Escape(PublishedPrefix)
        + @"(?<timestamp>\d{8}T\d{6}Z)"
        + @"(?:-(?<suffix>\d{3}))?"
        + Regex.Escape(PublishedExtension)
        + "$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Builds the UTC timestamp token used in snapshot identity.
    /// </summary>
    public static string CreateTimestampToken(DateTime utcTimestamp)
    {
        DateTime normalized = ServerSnapshotIdentityRules.TruncateToUtcSecond(utcTimestamp.ToUniversalTime());
        return normalized.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Builds the deterministic snapshot identifier for a timestamp token and collision suffix.
    /// </summary>
    public static string BuildSnapshotId(string timestampToken, int collisionSuffix = 0)
    {
        if (collisionSuffix <= 0)
            return timestampToken;

        return timestampToken + "-" + collisionSuffix.ToString("000", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Builds the deterministic published snapshot file name for a timestamp token.
    /// </summary>
    public static string BuildPublishedFileName(string timestampToken, int collisionSuffix = 0)
    {
        return PublishedPrefix + BuildSnapshotId(timestampToken, collisionSuffix) + PublishedExtension;
    }

    /// <summary>
    /// Parses a published snapshot file name into its identity metadata.
    /// </summary>
    public static bool TryParsePublishedFileName(string fileName, out ServerSnapshotIdentity identity)
    {
        identity = null;
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        Match match = PublishedNameRegex.Match(fileName.Trim());
        if (!match.Success)
            return false;

        string timestampToken = match.Groups["timestamp"].Value;
        if (!TryParseTimestampToken(timestampToken, out DateTime timestampUtc))
            return false;

        int collisionSuffix = 0;
        if (match.Groups["suffix"].Success
            && !int.TryParse(match.Groups["suffix"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out collisionSuffix))
        {
            return false;
        }

        identity = new ServerSnapshotIdentity
        {
            FileName = fileName,
            TimestampToken = timestampToken,
            TimestampUtc = timestampUtc,
            CollisionSuffix = collisionSuffix,
            SnapshotId = BuildSnapshotId(timestampToken, collisionSuffix)
        };
        return true;
    }

    /// <summary>
    /// Returns true when the file name strictly matches the published snapshot family.
    /// </summary>
    public static bool IsPublishedSnapshotFileName(string fileName)
    {
        return TryParsePublishedFileName(fileName, out _);
    }

    /// <summary>
    /// Resolves a unique published file name in the destination directory without overwriting.
    /// </summary>
    public static string ResolveUniquePublishedPath(string backupDirectory, string timestampToken)
    {
        for (int suffix = 0; suffix < 1000; suffix++)
        {
            string candidate = Path.Combine(backupDirectory, BuildPublishedFileName(timestampToken, suffix));
            if (!File.Exists(candidate))
                return candidate;
        }

        throw new IOException("Unable to resolve a unique snapshot file name.");
    }

    /// <summary>
    /// Lists retained snapshot identities ordered newest generation first.
    /// </summary>
    public static IReadOnlyList<ServerSnapshotRetentionCandidate> ListRetentionCandidates(string backupDirectory)
    {
        if (!Directory.Exists(backupDirectory))
            return Array.Empty<ServerSnapshotRetentionCandidate>();

        List<ServerSnapshotRetentionCandidate> candidates = new List<ServerSnapshotRetentionCandidate>();
        foreach (string filePath in Directory.GetFiles(backupDirectory))
        {
            string fileName = Path.GetFileName(filePath);
            if (!TryParsePublishedFileName(fileName, out ServerSnapshotIdentity identity))
                continue;

            candidates.Add(new ServerSnapshotRetentionCandidate
            {
                FilePath = filePath,
                Identity = identity
            });
        }

        return candidates
            .OrderByDescending(candidate => candidate.Identity.TimestampUtc)
            .ThenByDescending(candidate => candidate.Identity.CollisionSuffix)
            .ToList();
    }

    private static bool TryParseTimestampToken(string timestampToken, out DateTime timestampUtc)
    {
        timestampUtc = default;
        if (string.IsNullOrWhiteSpace(timestampToken))
            return false;

        return DateTime.TryParseExact(
            timestampToken,
            "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestampUtc);
    }
}

/// <summary>
/// One published snapshot candidate considered by retention pruning.
/// </summary>
public sealed class ServerSnapshotRetentionCandidate
{
    public string FilePath { get; set; }

    public ServerSnapshotIdentity Identity { get; set; }
}
