using System;

/// <summary>
/// Redacts explicitly known secret values before they are written to logs.
/// </summary>
public static class SecretSanitizer
{
    public const string RedactedPlaceholder = "[REDACTED]";

    /// <summary>
    /// Replaces exact known secret literals in a message. Does not perform keyword-based redaction.
    /// </summary>
    /// <param name="message">Text that may contain secret literals.</param>
    /// <param name="knownSecrets">Secret values to replace when present.</param>
    public static string RedactKnownSecrets(string message, params string[] knownSecrets)
    {
        if (string.IsNullOrEmpty(message) || knownSecrets == null || knownSecrets.Length == 0)
            return message;

        string sanitized = message;
        foreach (string secret in knownSecrets)
        {
            if (string.IsNullOrEmpty(secret))
                continue;

            sanitized = sanitized.Replace(secret, RedactedPlaceholder);
        }

        return sanitized;
    }
}
