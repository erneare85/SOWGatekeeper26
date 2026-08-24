using System;
using System.Buffers;
using System.Text;

/// <summary>
/// Formats exceptions for persistence with full secret redaction and bounded depth.
/// </summary>
internal static class ExceptionLogFormatter
{
    private const int MaxInnerDepth = 5;
    private const int MaxFormattedCharacters = 8000;
    private const string ExceptionBlockTruncationMarker = "[TRUNCATED: exception block exceeded max size]";

    /// <summary>
    /// Builds a sanitized exception block for file logging.
    /// </summary>
    internal static string Format(Exception ex, string additionalMessage, string[] knownSecrets, DateTimeOffset timestamp)
    {
        if (ex == null)
            return "[Logger] LogException called with a null exception." + Environment.NewLine;

        StringBuilder builder = new StringBuilder();
        builder.AppendLine("---------------");
        AppendExceptionDetails(builder, ex, knownSecrets, 0);
        builder.Append("Date: ").Append(timestamp.ToString("o")).AppendLine();
        builder.Append("Bot: ").AppendLine(Application.BotDisplayName ?? string.Empty);
        builder.Append("Bot Version: ").AppendLine(Application.BotVersion?.ToString() ?? string.Empty);
        string extra = SecretSanitizer.RedactKnownSecrets(additionalMessage ?? string.Empty, knownSecrets);
        if (!string.IsNullOrEmpty(extra))
            builder.AppendLine(extra);
        builder.AppendLine("---------------");

        string formatted = builder.ToString();
        if (formatted.Length > MaxFormattedCharacters)
        {
            formatted = UnicodeBoundedText.TruncateWithMarker(
                formatted,
                MaxFormattedCharacters,
                ExceptionBlockTruncationMarker);
        }

        if (!formatted.EndsWith(Environment.NewLine, StringComparison.Ordinal))
            formatted += Environment.NewLine;

        return formatted;
    }

    private static void AppendExceptionDetails(StringBuilder builder, Exception ex, string[] knownSecrets, int depth)
    {
        if (ex == null || depth > MaxInnerDepth)
            return;

        if (depth > 0)
            builder.Append("Inner exception #").Append(depth).AppendLine(":");

        builder.Append("Exception: ").AppendLine(ex.GetType().FullName);
        builder.Append("Message: ").AppendLine(SecretSanitizer.RedactKnownSecrets(ex.Message ?? string.Empty, knownSecrets));
        string stackTrace = ex.StackTrace == null ? "(none)" : ex.StackTrace.Trim();
        builder.Append("Stack trace: ").AppendLine(SecretSanitizer.RedactKnownSecrets(stackTrace, knownSecrets));
        AppendExceptionDetails(builder, ex.InnerException, knownSecrets, depth + 1);
    }
}

/// <summary>
/// UTF-8 safe truncation helpers for oversized log records.
/// </summary>
internal static class Utf8LogTruncation
{
    private const string TruncationMarker = "[TRUNCATED: record exceeded max log size]";
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LenientUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// Sanitizes, compares against max size, and truncates with marker when needed.
    /// </summary>
    internal static byte[] Truncate(byte[] payload, long maxFileBytes, Encoding encoding)
    {
        if (payload == null)
            payload = Array.Empty<byte>();

        _ = encoding;
        byte[] sanitized = SanitizeUtf8Bytes(payload);
        if (sanitized.LongLength <= maxFileBytes)
            return sanitized;

        byte[] markerBytes = StrictUtf8.GetBytes(TruncationMarker);
        if (markerBytes.LongLength >= maxFileBytes)
            return TrimToValidUtf8(markerBytes, (int)maxFileBytes);

        int maxContentLength = (int)(maxFileBytes - markerBytes.LongLength);
        byte[] contentPrefix = TrimToValidUtf8(sanitized, maxContentLength);
        byte[] result = new byte[contentPrefix.Length + markerBytes.Length];
        Buffer.BlockCopy(contentPrefix, 0, result, 0, contentPrefix.Length);
        Buffer.BlockCopy(markerBytes, 0, result, contentPrefix.Length, markerBytes.Length);
        return result;
    }

    internal static byte[] TrimToValidUtf8(byte[] bytes, int maxBytes, Encoding encoding)
    {
        _ = encoding;
        return TrimToValidUtf8(bytes, maxBytes);
    }

    /// <summary>
    /// Returns the longest UTF-8 prefix that fits within maxBytes without splitting code points.
    /// </summary>
    internal static byte[] TrimToValidUtf8(byte[] bytes, int maxBytes)
    {
        if (bytes == null || bytes.Length == 0 || maxBytes <= 0)
            return Array.Empty<byte>();

        byte[] sanitized = SanitizeUtf8Bytes(bytes);
        if (sanitized.Length <= maxBytes)
            return sanitized;

        int offset = 0;
        int lastGoodEnd = 0;
        while (offset < sanitized.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf8(sanitized.AsSpan(offset), out Rune rune, out int consumed);
            if (status != OperationStatus.Done)
                break;

            if (!Rune.IsValid(rune.Value))
                break;

            int nextEnd = lastGoodEnd + consumed;
            if (nextEnd > maxBytes)
                break;

            lastGoodEnd = nextEnd;
            offset += consumed;
        }

        byte[] result = new byte[lastGoodEnd];
        if (lastGoodEnd > 0)
            Buffer.BlockCopy(sanitized, 0, result, 0, lastGoodEnd);

        return result;
    }

    /// <summary>
    /// Replaces invalid UTF-8 sequences with U+FFFD before persistence.
    /// </summary>
    internal static byte[] SanitizeUtf8Bytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return Array.Empty<byte>();

        try
        {
            StrictUtf8.GetString(bytes);
            return bytes;
        }
        catch (DecoderFallbackException)
        {
            string decoded = LenientUtf8.GetString(bytes);
            return StrictUtf8.GetBytes(decoded);
        }
    }
}
