using System;
using System.Globalization;

/// <summary>
/// Validates manifest snapshot identity against published archive naming metadata.
/// </summary>
public static class ServerSnapshotIdentityRules
{
    /// <summary>
    /// Canonical UTC timestamp format written by the snapshot creator.
    /// </summary>
    public const string ManifestTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffff'Z'";

    /// <summary>
    /// Parses a manifest timestamp using the strict creator contract.
    /// </summary>
    public static bool TryParseManifestTimestampUtc(string value, out DateTime timestampUtc)
    {
        timestampUtc = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (value.IndexOf('+') >= 0)
            return false;

        if (!value.EndsWith("Z", StringComparison.Ordinal))
            return false;

        if (value.Length != 28)
            return false;

        return DateTime.TryParseExact(
            value,
            ManifestTimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestampUtc)
            && timestampUtc.Kind == DateTimeKind.Utc;
    }

    /// <summary>
    /// Validates snapshot id and timestamp correspondence between manifest and archive identity.
    /// </summary>
    public static bool MatchesArchiveIdentity(
        ServerSnapshotManifest manifest,
        ServerSnapshotIdentity identity,
        out string safeMessage)
    {
        safeMessage = null;
        if (manifest == null || identity == null)
        {
            safeMessage = "Snapshot identity metadata is required.";
            return false;
        }

        if (!string.Equals(manifest.SnapshotId, identity.SnapshotId, StringComparison.OrdinalIgnoreCase))
        {
            safeMessage = "Manifest snapshot identity does not match the archive name.";
            return false;
        }

        if (!TryParseManifestTimestampUtc(manifest.TimestampUtc, out DateTime manifestTimestampUtc))
        {
            safeMessage = "Manifest timestampUtc must use the canonical UTC format.";
            return false;
        }

        DateTime manifestSecond = TruncateToUtcSecond(manifestTimestampUtc);
        DateTime identitySecond = TruncateToUtcSecond(identity.TimestampUtc);
        if (manifestSecond != identitySecond)
        {
            safeMessage = "Manifest timestampUtc does not match the archive name timestamp.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Truncates a UTC timestamp to whole-second precision used by published file names.
    /// </summary>
    public static DateTime TruncateToUtcSecond(DateTime timestampUtc)
    {
        DateTime utc = timestampUtc.ToUniversalTime();
        return new DateTime(
            utc.Year,
            utc.Month,
            utc.Day,
            utc.Hour,
            utc.Minute,
            utc.Second,
            DateTimeKind.Utc);
    }
}
