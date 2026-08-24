using System;
using System.Collections.Generic;

/// <summary>
/// Collects sensitive command inputs for defensive technical logging redaction.
/// </summary>
internal static class PzCommandSensitiveData
{
    /// <summary>
    /// Builds the known-secret list for one PZ command presentation.
    /// </summary>
    internal static string[] CollectKnownSecrets(params string[] sensitiveValues)
    {
        if (sensitiveValues == null || sensitiveValues.Length == 0)
            return Array.Empty<string>();

        List<string> secrets = new List<string>(sensitiveValues.Length);
        foreach (string value in sensitiveValues)
        {
            if (!string.IsNullOrEmpty(value))
                secrets.Add(value);
        }

        return secrets.ToArray();
    }
}
