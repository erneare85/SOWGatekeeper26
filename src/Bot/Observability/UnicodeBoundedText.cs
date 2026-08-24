using System;
using System.Text;

/// <summary>
/// Unicode-safe text truncation helpers.
/// </summary>
internal static class UnicodeBoundedText
{
    /// <summary>
    /// Truncates text to a rune boundary without exceeding maxCharacters.
    /// </summary>
    internal static string TruncateToRuneBoundary(string value, int maxCharacters)
    {
        if (string.IsNullOrEmpty(value) || maxCharacters <= 0)
            return string.Empty;

        if (value.Length <= maxCharacters)
            return value;

        int end = 0;
        for (int index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out Rune rune))
                break;

            int nextEnd = index + rune.Utf16SequenceLength;
            if (nextEnd > maxCharacters)
                break;

            end = nextEnd;
            index = nextEnd;
        }

        return end <= 0 ? string.Empty : value.Substring(0, end);
    }

    /// <summary>
    /// Truncates text and appends a full marker within the character budget.
    /// </summary>
    internal static string TruncateWithMarker(string value, int maxCharacters, string marker)
    {
        if (string.IsNullOrEmpty(marker))
            return TruncateToRuneBoundary(value, maxCharacters);

        string suffix = Environment.NewLine + marker;
        if (suffix.Length >= maxCharacters)
            return TruncateToRuneBoundary(suffix, maxCharacters);

        int maxContentLength = maxCharacters - suffix.Length;
        return TruncateToRuneBoundary(value ?? string.Empty, maxContentLength) + suffix;
    }
}
