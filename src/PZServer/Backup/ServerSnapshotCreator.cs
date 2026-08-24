using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

/// <summary>
/// Creates a temporary snapshot archive with manifest and logical-root inventory.
/// </summary>
public sealed class ServerSnapshotCreator
{
    private readonly IServerSnapshotFileSystem fileSystem;

    /// <summary>
    /// Optional test hook invoked at controlled creation checkpoints.
    /// </summary>
    internal static Action<string> TestCheckpoint;

    /// <summary>
    /// Optional test hook invoked immediately before copying one source file into the archive.
    /// </summary>
    internal static Action<string, string> TestBeforeCopyFile;

    /// <summary>
    /// Optional test hook invoked during source capture while the exclusive read handle is held.
    /// </summary>
    internal static Action<string, string> TestDuringCopyFile;

    /// <summary>
    /// Creates a snapshot creator with production filesystem defaults.
    /// </summary>
    public ServerSnapshotCreator()
        : this(SystemServerSnapshotFileSystem.Production)
    {
    }

    /// <summary>
    /// Creates a snapshot creator with an injectable filesystem collaborator.
    /// </summary>
    public ServerSnapshotCreator(IServerSnapshotFileSystem fileSystem)
    {
        this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
    }

    /// <summary>
    /// Creates a temporary snapshot archive and returns the manifest used for validation.
    /// </summary>
    public ServerSnapshotManifest CreateTemporarySnapshot(
        IReadOnlyDictionary<string, string> sourceRoots,
        string temporaryArchivePath,
        string snapshotId,
        DateTime timestampUtc,
        CancellationToken cancellationToken)
    {
        if (sourceRoots == null)
            throw new ArgumentNullException(nameof(sourceRoots));
        if (string.IsNullOrWhiteSpace(temporaryArchivePath))
            throw new ArgumentException("Temporary archive path is required.", nameof(temporaryArchivePath));
        if (string.IsNullOrWhiteSpace(snapshotId))
            throw new ArgumentException("Snapshot id is required.", nameof(snapshotId));

        ValidateRequiredSources(sourceRoots);
        InvokeCheckpoint("before-create");

        string parentDirectory = Path.GetDirectoryName(temporaryArchivePath);
        if (!string.IsNullOrEmpty(parentDirectory))
            Directory.CreateDirectory(parentDirectory);

        if (File.Exists(temporaryArchivePath))
            File.Delete(temporaryArchivePath);

        List<ServerSnapshotManifestEntry> entries = new List<ServerSnapshotManifestEntry>();
        long totalBytes = 0;

        using (FileStream archiveStream = new FileStream(
                   temporaryArchivePath,
                   FileMode.CreateNew,
                   FileAccess.ReadWrite,
                   FileShare.None))
        using (ZipArchive archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InvokeCheckpoint("root-" + logicalRoot);

                string sourceDirectory = sourceRoots[logicalRoot];
                AppendDirectoryEntries(
                    archive,
                    logicalRoot,
                    sourceDirectory,
                    entries,
                    ref totalBytes,
                    cancellationToken);
            }

            ServerSnapshotManifest manifest = BuildManifest(snapshotId, timestampUtc, entries, totalBytes);
            WriteManifestEntry(archive, manifest);
            InvokeCheckpoint("after-manifest");
        }

        InvokeCheckpoint("after-close");
        cancellationToken.ThrowIfCancellationRequested();
        return BuildManifest(snapshotId, timestampUtc, entries, totalBytes);
    }

    private static void ValidateRequiredSources(IReadOnlyDictionary<string, string> sourceRoots)
    {
        foreach (string logicalRoot in ServerSnapshotLogicalRoots.RequiredRoots)
        {
            if (!sourceRoots.TryGetValue(logicalRoot, out string sourcePath)
                || string.IsNullOrWhiteSpace(sourcePath)
                || !Directory.Exists(sourcePath))
            {
                throw new DirectoryNotFoundException("Required backup source root is missing: " + logicalRoot);
            }
        }
    }

    private void AppendDirectoryEntries(
        ZipArchive archive,
        string logicalRoot,
        string sourceDirectory,
        List<ServerSnapshotManifestEntry> entries,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        fileSystem.EnsureAccessibleNotReparse(sourceDirectory, requireDirectory: true);

        foreach (string filePath in fileSystem.EnumerateFilesWithoutReparseFollow(sourceDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            fileSystem.EnsureAccessibleNotReparse(filePath, requireDirectory: false);

            string relativeWithinRoot = GetRelativePath(sourceDirectory, filePath);
            string archiveRelativePath = ServerSnapshotPathRules.CombineLogicalPath(logicalRoot, relativeWithinRoot);
            if (!ServerSnapshotPathRules.IsSafeRelativeArchivePath(archiveRelativePath))
                throw new InvalidOperationException("Unsafe archive path generated during snapshot creation.");

            TestBeforeCopyFile?.Invoke(archiveRelativePath, filePath);

            ZipArchiveEntry zipEntry = archive.CreateEntry(archiveRelativePath, CompressionLevel.Optimal);
            byte[] hash;
            long fileSize;
            using (FileStream sourceStream = new FileStream(
                       filePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None))
            {
                fileSize = sourceStream.Length;
                ServerSnapshotByteLimits.EnsureCanAddEntry(entries.Count, totalBytes, fileSize);

                using (Stream entryStream = zipEntry.Open())
                using (Stream observedSource = new CopyObservationStream(sourceStream, () =>
                           TestDuringCopyFile?.Invoke(archiveRelativePath, filePath)))
                {
                    hash = ServerSnapshotHasher.CopyStreamWithSha256(observedSource, entryStream, fileSize);
                }

                if (sourceStream.Length != fileSize)
                    throw new IOException("Snapshot source file changed during capture.");
            }

            entries.Add(new ServerSnapshotManifestEntry
            {
                RelativePath = archiveRelativePath,
                SizeBytes = fileSize,
                Sha256 = ServerSnapshotManifestEntry.FormatSha256(hash)
            });
            totalBytes = checked(totalBytes + fileSize);
        }
    }

    /// <summary>
    /// Invokes an optional observer on the first read while forwarding stream operations.
    /// </summary>
    private sealed class CopyObservationStream : Stream
    {
        private readonly Stream inner;
        private readonly Action onFirstRead;
        private bool observed;

        public CopyObservationStream(Stream inner, Action onFirstRead)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
            this.onFirstRead = onFirstRead;
        }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!observed)
            {
                observed = true;
                onFirstRead?.Invoke();
            }

            return inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ServerSnapshotManifest BuildManifest(
        string snapshotId,
        DateTime timestampUtc,
        List<ServerSnapshotManifestEntry> entries,
        long totalBytes)
    {
        DateTime normalizedTimestamp = ServerSnapshotIdentityRules.TruncateToUtcSecond(timestampUtc.ToUniversalTime());
        return new ServerSnapshotManifest
        {
            FormatVersion = ServerSnapshotManifest.CurrentFormatVersion,
            SnapshotId = snapshotId,
            TimestampUtc = normalizedTimestamp.ToString(ServerSnapshotIdentityRules.ManifestTimestampFormat, CultureInfo.InvariantCulture),
            LogicalRoots = new List<string>(ServerSnapshotLogicalRoots.RequiredRoots),
            Entries = entries,
            TotalBytes = totalBytes,
            TotalEntries = entries.Count
        };
    }

    private static void WriteManifestEntry(ZipArchive archive, ServerSnapshotManifest manifest)
    {
        ZipArchiveEntry manifestEntry = archive.CreateEntry(ServerSnapshotPathRules.CanonicalManifestRelativePath, CompressionLevel.Optimal);
        using (Stream entryStream = manifestEntry.Open())
        using (StreamWriter writer = new StreamWriter(entryStream, new UTF8Encoding(false)))
        {
            writer.Write(manifest.ToJson());
        }
    }

    private static string GetRelativePath(string rootDirectory, string fullPath)
    {
        string normalizedRoot = Path.GetFullPath(rootDirectory);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            normalizedRoot += Path.DirectorySeparatorChar;

        string normalizedFile = Path.GetFullPath(fullPath);
        if (!normalizedFile.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("File path escapes the declared source root.");

        string relative = normalizedFile.Substring(normalizedRoot.Length);
        return ServerSnapshotPathRules.NormalizeRelativePath(relative);
    }

    private static void InvokeCheckpoint(string name)
    {
        TestCheckpoint?.Invoke(name);
    }
}
