using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

/// <summary>
/// Validates snapshot archives against their embedded manifest and safety rules.
/// </summary>
public sealed class ServerSnapshotValidator
{
    public const long MaxUncompressedBytesPerArchive = ServerSnapshotManifest.MaxTotalBytes;

    /// <summary>
    /// Advisory compression ratio retained for diagnostics; absolute byte limits are authoritative.
    /// </summary>
    public const int MaxCompressionRatio = 100;

    /// <summary>
    /// Validates a snapshot archive on disk and returns a typed result.
    /// </summary>
    public ServerSnapshotValidationResult ValidateArchive(string archivePath, string expectedSnapshotId = null)
    {
        ServerSnapshotIdentity expectedIdentity = null;
        if (!string.IsNullOrWhiteSpace(archivePath)
            && ServerSnapshotNaming.TryParsePublishedFileName(Path.GetFileName(archivePath), out ServerSnapshotIdentity parsedIdentity))
        {
            expectedIdentity = parsedIdentity;
            if (!string.IsNullOrWhiteSpace(expectedSnapshotId)
                && !string.Equals(parsedIdentity.SnapshotId, expectedSnapshotId, StringComparison.OrdinalIgnoreCase))
            {
                expectedIdentity = new ServerSnapshotIdentity
                {
                    SnapshotId = expectedSnapshotId,
                    TimestampToken = parsedIdentity.TimestampToken,
                    TimestampUtc = parsedIdentity.TimestampUtc,
                    CollisionSuffix = parsedIdentity.CollisionSuffix,
                    FileName = parsedIdentity.FileName
                };
            }
        }
        else if (!string.IsNullOrWhiteSpace(expectedSnapshotId))
        {
            expectedIdentity = new ServerSnapshotIdentity { SnapshotId = expectedSnapshotId };
        }

        return ValidateArchive(archivePath, expectedIdentity);
    }

    /// <summary>
    /// Validates a snapshot archive on disk against optional published identity metadata.
    /// </summary>
    public ServerSnapshotValidationResult ValidateArchive(string archivePath, ServerSnapshotIdentity expectedIdentity)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ArchiveMissing,
                safeMessage: "Snapshot archive was not found.");
        }

        try
        {
            using (FileStream stream = new FileStream(
                       archivePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
            {
                return ValidateArchive(archive, expectedIdentity);
            }
        }
        catch (InvalidDataException ex)
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ArchiveUnreadable,
                technicalException: ex,
                safeMessage: "Snapshot archive is corrupt or unreadable.");
        }
        catch (IOException ex)
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ArchiveUnreadable,
                technicalException: ex,
                safeMessage: "Snapshot archive could not be opened.");
        }
    }

    /// <summary>
    /// Validates an opened snapshot archive and returns a typed result.
    /// </summary>
    public ServerSnapshotValidationResult ValidateArchive(ZipArchive archive, string expectedSnapshotId = null)
    {
        ServerSnapshotIdentity expectedIdentity = string.IsNullOrWhiteSpace(expectedSnapshotId)
            ? null
            : new ServerSnapshotIdentity { SnapshotId = expectedSnapshotId };
        return ValidateArchive(archive, expectedIdentity);
    }

    /// <summary>
    /// Validates an opened snapshot archive against optional published identity metadata.
    /// </summary>
    public ServerSnapshotValidationResult ValidateArchive(ZipArchive archive, ServerSnapshotIdentity expectedIdentity)
    {
        if (archive == null)
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ArchiveUnreadable,
                safeMessage: "Archive handle is required.");
        }

        HashSet<string> seenArchivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<ZipArchiveEntry> manifestCandidates = new List<ZipArchiveEntry>();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                continue;

            string normalizedEntryPath = ServerSnapshotPathRules.NormalizeRelativePath(entry.FullName);
            if (!ServerSnapshotPathRules.IsSafeRelativeArchivePath(normalizedEntryPath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.UnsafePath,
                    safeMessage: "Archive contains an unsafe entry path.");
            }

            if (ServerSnapshotPathRules.IsReservedDeviceNameInPath(normalizedEntryPath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ReservedName,
                    safeMessage: "Archive contains a reserved device name.");
            }

            if (!seenArchivePaths.Add(normalizedEntryPath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.DuplicateEntry,
                    safeMessage: "Archive contains duplicate entry paths.");
            }

            if (ServerSnapshotPathRules.IsCanonicalManifestPath(normalizedEntryPath))
            {
                if (entry.Length > ServerSnapshotManifest.MaxManifestUtf8Bytes)
                {
                    return Fail(
                        ServerSnapshotValidationOutcome.ManifestLimitsExceeded,
                        safeMessage: "Manifest entry exceeds supported byte limits.");
                }

                manifestCandidates.Add(entry);
                continue;
            }

            if (IsZipBombCandidate(entry))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ZipBombDetected,
                    safeMessage: "Archive entry exceeds supported compression limits.");
            }
        }

        if (manifestCandidates.Count == 0)
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ManifestMissing,
                safeMessage: "Manifest entry is missing.");
        }

        if (manifestCandidates.Count > 1)
        {
            return Fail(
                ServerSnapshotValidationOutcome.DuplicateEntry,
                safeMessage: "Archive contains duplicate manifest entries.");
        }

        ZipArchiveEntry manifestZipEntry = manifestCandidates[0];
        ServerSnapshotValidationResult manifestReadResult = ReadManifestEntry(manifestZipEntry, out ServerSnapshotManifest manifest);
        if (!manifestReadResult.IsSuccess)
            return manifestReadResult;

        if (expectedIdentity != null)
        {
            if (!string.IsNullOrWhiteSpace(expectedIdentity.SnapshotId)
                && !string.Equals(manifest.SnapshotId, expectedIdentity.SnapshotId, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ManifestIdentityMismatch,
                    manifest,
                    "Manifest snapshot identity does not match the archive name.");
            }

            if (!string.IsNullOrWhiteSpace(expectedIdentity.TimestampToken)
                && !ServerSnapshotIdentityRules.MatchesArchiveIdentity(manifest, expectedIdentity, out string identityError))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ManifestIdentityMismatch,
                    manifest,
                    identityError);
            }
        }

        HashSet<string> declaredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long computedTotalBytes = 0;

        foreach (ServerSnapshotManifestEntry declaredEntry in manifest.Entries)
        {
            if (declaredEntry == null
                || string.IsNullOrWhiteSpace(declaredEntry.RelativePath)
                || declaredEntry.SizeBytes < 0
                || declaredEntry.SizeBytes > ServerSnapshotManifest.MaxTotalBytes
                || !ServerSnapshotManifestEntry.TryParseSha256(declaredEntry.Sha256, out _))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ManifestMalformed,
                    manifest,
                    "Manifest contains an invalid entry declaration.");
            }

            string normalizedDeclaredPath = ServerSnapshotPathRules.NormalizeRelativePath(declaredEntry.RelativePath);
            if (!ServerSnapshotPathRules.IsSafeRelativeArchivePath(normalizedDeclaredPath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.UnsafePath,
                    manifest,
                    "Manifest declares an unsafe entry path.");
            }

            if (!ServerSnapshotPathRules.TryGetDataLogicalRoot(normalizedDeclaredPath, out _))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.LogicalRootInvalid,
                    manifest,
                    "Manifest declares a data entry outside the required logical roots.");
            }

            if (!declaredPaths.Add(normalizedDeclaredPath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.DuplicateEntry,
                    manifest,
                    "Manifest contains duplicate entry declarations.");
            }

            ZipArchiveEntry zipEntry = archive.GetEntry(normalizedDeclaredPath)
                ?? archive.GetEntry(normalizedDeclaredPath.Replace('/', '\\'));

            if (zipEntry == null)
            {
                return Fail(
                    ServerSnapshotValidationOutcome.MissingEntry,
                    manifest,
                    "Manifest declares an entry that is missing from the archive.");
            }

            if (zipEntry.Length != declaredEntry.SizeBytes)
            {
                return Fail(
                    ServerSnapshotValidationOutcome.SizeMismatch,
                    manifest,
                    "Manifest size metadata does not match the archive entry.");
            }

            if (IsZipBombCandidate(zipEntry))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ZipBombDetected,
                    manifest,
                    "Archive entry exceeds supported compression limits.");
            }

            try
            {
                using (Stream entryStream = zipEntry.Open())
                {
                    byte[] computedHash = ServerSnapshotHasher.ComputeStreamSha256WithLimit(
                        entryStream,
                        declaredEntry.SizeBytes,
                        out _);
                    string computedHex = ServerSnapshotManifestEntry.FormatSha256(computedHash);
                    if (!string.Equals(computedHex, declaredEntry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail(
                            ServerSnapshotValidationOutcome.ChecksumMismatch,
                            manifest,
                            "Manifest checksum metadata does not match the archive entry.");
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                return new ServerSnapshotValidationResult(
                    ServerSnapshotValidationOutcome.ChecksumMismatch,
                    manifest,
                    ex,
                    "Manifest checksum metadata does not match the archive entry.");
            }

            if (!ServerSnapshotByteLimits.TryAdd(computedTotalBytes, declaredEntry.SizeBytes, out computedTotalBytes)
                || computedTotalBytes > MaxUncompressedBytesPerArchive)
            {
                return Fail(
                    ServerSnapshotValidationOutcome.ZipBombDetected,
                    manifest,
                    "Archive exceeds supported uncompressed size limits.");
            }
        }

        foreach (string archivePath in seenArchivePaths)
        {
            if (ServerSnapshotPathRules.IsCanonicalManifestPath(archivePath))
                continue;

            if (!declaredPaths.Contains(archivePath))
            {
                return Fail(
                    ServerSnapshotValidationOutcome.UndeclaredEntry,
                    manifest,
                    "Archive contains an undeclared entry.");
            }
        }

        if (manifest.TotalEntries != manifest.Entries.Count)
        {
            return Fail(
                ServerSnapshotValidationOutcome.TotalsMismatch,
                manifest,
                "Manifest totalEntries does not match the declared inventory.");
        }

        if (manifest.TotalBytes != computedTotalBytes)
        {
            return Fail(
                ServerSnapshotValidationOutcome.TotalsMismatch,
                manifest,
                "Manifest totalBytes does not match the declared inventory.");
        }

        return ServerSnapshotValidationResult.Success(manifest);
    }

    /// <summary>
    /// Backward-compatible wrapper retained for existing call sites.
    /// </summary>
    public bool TryValidateArchive(string archivePath, out ServerSnapshotManifest manifest, out string error)
    {
        ServerSnapshotValidationResult result = ValidateArchive(archivePath);
        manifest = result.Manifest;
        error = result.IsSuccess ? null : result.SafeMessage;
        return result.IsSuccess;
    }

    private static ServerSnapshotValidationResult ReadManifestEntry(
        ZipArchiveEntry manifestZipEntry,
        out ServerSnapshotManifest manifest)
    {
        manifest = null;
        if (manifestZipEntry.Length < 0
            || manifestZipEntry.Length > ServerSnapshotManifest.MaxManifestUtf8Bytes)
        {
            return Fail(
                ServerSnapshotValidationOutcome.ManifestLimitsExceeded,
                safeMessage: "Manifest entry exceeds supported byte limits.");
        }

        string manifestJson;
        try
        {
            using (Stream manifestStream = manifestZipEntry.Open())
            {
                manifestJson = ServerSnapshotByteLimits.ReadUtf8StringWithLimit(
                    manifestStream,
                    ServerSnapshotManifest.MaxManifestUtf8Bytes,
                    out _);
            }
        }
        catch (InvalidDataException ex)
        {
            ServerSnapshotValidationOutcome outcome = ex.Message.IndexOf("UTF-8", StringComparison.OrdinalIgnoreCase) >= 0
                || ex.Message.IndexOf("BOM", StringComparison.OrdinalIgnoreCase) >= 0
                ? ServerSnapshotValidationOutcome.ManifestMalformed
                : ServerSnapshotValidationOutcome.ManifestLimitsExceeded;

            return new ServerSnapshotValidationResult(
                outcome,
                technicalException: ex,
                safeMessage: outcome == ServerSnapshotValidationOutcome.ManifestMalformed
                    ? "Manifest JSON is malformed."
                    : "Manifest entry exceeds supported byte limits.");
        }

        if (!ServerSnapshotManifest.TryParse(manifestJson, out manifest, out string parseError))
        {
            return new ServerSnapshotValidationResult(
                ServerSnapshotValidationOutcome.ManifestMalformed,
                safeMessage: parseError);
        }

        return ServerSnapshotValidationResult.Success(manifest);
    }

    private static ServerSnapshotValidationResult Fail(
        ServerSnapshotValidationOutcome outcome,
        ServerSnapshotManifest manifest = null,
        string safeMessage = null)
    {
        return new ServerSnapshotValidationResult(outcome, manifest, safeMessage: safeMessage);
    }

    /// <summary>
    /// Detects malformed or oversized archive entries using absolute byte limits and stored metadata integrity.
    /// Highly compressible but bounded local snapshots are accepted; compression ratio is advisory only.
    /// </summary>
    private static bool IsZipBombCandidate(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxUncompressedBytesPerArchive)
            return true;

        if (entry.CompressedLength <= 0 && entry.Length > 0)
            return true;

        return false;
    }
}
