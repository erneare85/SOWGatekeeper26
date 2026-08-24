using System;
using System.IO;

/// <summary>
/// Overflow-safe size accounting shared by snapshot creation, validation and restore.
/// </summary>
public static class ServerSnapshotByteLimits
{
    private static readonly System.Text.UTF8Encoding StrictUtf8Encoding =
        new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };
    /// <summary>
    /// Ensures another manifest entry can be added without exceeding supported inventory limits.
    /// </summary>
    public static void EnsureCanAddEntry(int currentEntryCount, long currentTotalBytes, long fileSizeBytes)
    {
        if (fileSizeBytes < 0)
            throw new InvalidOperationException("Snapshot entry size cannot be negative.");

        if (currentEntryCount + 1 > ServerSnapshotManifest.MaxEntries)
            throw new InvalidOperationException("Snapshot entry count exceeds supported limits.");

        if (!TryAdd(currentTotalBytes, fileSizeBytes, out long newTotalBytes)
            || newTotalBytes > ServerSnapshotManifest.MaxTotalBytes)
        {
            throw new InvalidOperationException("Snapshot total size exceeds supported limits.");
        }
    }

    /// <summary>
    /// Returns true when an archive entry exceeds the advisory compression ratio threshold.
    /// Validation does not reject archives solely on this signal; absolute byte limits are authoritative.
    /// </summary>
    public static bool ExceedsCompressionRatio(long uncompressedBytes, long compressedBytes, int maxRatio)
    {
        if (compressedBytes <= 0 || uncompressedBytes <= 0)
            return false;

        if (uncompressedBytes > ServerSnapshotManifest.MaxTotalBytes)
            return true;

        if (maxRatio <= 0)
            return true;

        if (uncompressedBytes > long.MaxValue / maxRatio)
            return compressedBytes > 0;

        return uncompressedBytes > compressedBytes * maxRatio;
    }

    /// <summary>
    /// Adds two non-negative sizes when the result stays within <see cref="long"/> range.
    /// </summary>
    public static bool TryAdd(long left, long right, out long sum)
    {
        sum = left + right;
        return sum >= left && sum >= right;
    }

    /// <summary>
    /// Reads UTF-8 text from a stream while enforcing a hard byte ceiling.
    /// </summary>
    public static string ReadUtf8StringWithLimit(Stream stream, int maxBytes, out int bytesRead)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        byte[] buffer = new byte[Math.Min(maxBytes, 81920)];
        using (MemoryStream collector = new MemoryStream())
        {
            bytesRead = 0;
            int read;
            while ((read = stream.Read(buffer, 0, Math.Min(buffer.Length, maxBytes - bytesRead))) > 0)
            {
                bytesRead += read;
                collector.Write(buffer, 0, read);
                if (bytesRead > maxBytes)
                    throw new InvalidDataException("Snapshot manifest exceeds supported byte limits.");
            }

            if (bytesRead == maxBytes && stream.ReadByte() >= 0)
                throw new InvalidDataException("Snapshot manifest exceeds supported byte limits.");

            byte[] payload = collector.ToArray();
            if (payload.Length >= Utf8Bom.Length
                && payload[0] == Utf8Bom[0]
                && payload[1] == Utf8Bom[1]
                && payload[2] == Utf8Bom[2])
            {
                throw new InvalidDataException("Snapshot manifest must not include a UTF-8 BOM.");
            }

            try
            {
                return StrictUtf8Encoding.GetString(payload);
            }
            catch (System.Text.DecoderFallbackException ex)
            {
                throw new InvalidDataException("Snapshot manifest contains invalid UTF-8.", ex);
            }
        }
    }
}
