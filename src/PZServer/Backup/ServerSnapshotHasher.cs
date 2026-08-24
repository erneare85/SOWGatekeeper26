using System;
using System.IO;
using System.Security.Cryptography;

/// <summary>
/// Streams file content through SHA-256 without loading entire files into memory.
/// </summary>
public static class ServerSnapshotHasher
{
    /// <summary>
    /// Computes the SHA-256 hash for a file on disk.
    /// </summary>
    public static byte[] ComputeFileSha256(string filePath)
    {
        using (FileStream stream = new FileStream(
                   filePath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.None))
        {
            return ComputeStreamSha256WithLimit(stream, expectedBytes: -1, out _);
        }
    }

    /// <summary>
    /// Computes the SHA-256 hash for a file while enforcing an exact byte limit and EOF.
    /// </summary>
    public static byte[] ComputeFileSha256WithLimit(string filePath, long expectedBytes, out long bytesRead)
    {
        using (FileStream stream = new FileStream(
                   filePath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.None))
        {
            return ComputeStreamSha256WithLimit(stream, expectedBytes, out bytesRead);
        }
    }

    /// <summary>
    /// Computes the SHA-256 hash for an open readable stream without closing it.
    /// </summary>
    public static byte[] ComputeStreamSha256(Stream stream)
    {
        return ComputeStreamSha256WithLimit(stream, expectedBytes: -1, out _);
    }

    /// <summary>
    /// Computes the SHA-256 hash while counting bytes and optionally enforcing exact EOF.
    /// </summary>
    public static byte[] ComputeStreamSha256WithLimit(Stream stream, long expectedBytes, out long bytesRead)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        long originalPosition = stream.CanSeek ? stream.Position : 0;
        bytesRead = 0;
        byte[] buffer = new byte[81920];
        using (SHA256 hasher = SHA256.Create())
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                bytesRead += read;
                if (expectedBytes >= 0 && bytesRead > expectedBytes)
                    throw new InvalidDataException("Snapshot stream exceeded the declared entry size.");

                hasher.TransformBlock(buffer, 0, read, null, 0);
            }

            if (expectedBytes >= 0 && bytesRead != expectedBytes)
                throw new InvalidDataException("Snapshot stream size does not match declared metadata.");

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (stream.CanSeek)
                stream.Position = originalPosition;

            return hasher.Hash;
        }
    }

    /// <summary>
    /// Copies a source stream into a destination while hashing and enforcing an exact byte count.
    /// </summary>
    public static byte[] CopyStreamWithSha256(Stream source, Stream destination, long expectedBytes)
    {
        if (source == null)
            throw new ArgumentNullException(nameof(source));
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));
        if (expectedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedBytes));

        byte[] buffer = new byte[81920];
        long copied = 0;
        using (SHA256 hasher = SHA256.Create())
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied += read;
                if (copied > expectedBytes)
                    throw new InvalidDataException("Snapshot source stream exceeded the declared file size.");

                hasher.TransformBlock(buffer, 0, read, null, 0);
                destination.Write(buffer, 0, read);
            }

            if (copied != expectedBytes)
                throw new InvalidDataException("Snapshot source stream size does not match declared metadata.");

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hasher.Hash;
        }
    }
}
