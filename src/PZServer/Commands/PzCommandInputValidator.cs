using System;

/// <summary>
/// Validates PZ command parameters to prevent stdin injection.
/// </summary>
public static class PzCommandInputValidator
{
    /// <summary>
    /// Rejects CR, LF and NUL in any command parameter.
    /// </summary>
    public static bool ContainsControlCharacters(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (char character in value)
        {
            if (character == '\r' || character == '\n' || character == '\0')
                return true;
        }

        return false;
    }

    /// <summary>
    /// Validates quoted username-style parameters.
    /// </summary>
    public static bool IsValidQuotedParameter(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (ContainsControlCharacters(value))
            return false;

        return value.IndexOf('"') < 0;
    }

    /// <summary>
    /// Validates changeoption names.
    /// </summary>
    public static bool IsValidOptionName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (ContainsControlCharacters(value))
            return false;

        foreach (char character in value)
        {
            if (!char.IsLetterOrDigit(character) && character != '_' && character != '-')
                return false;
        }

        return true;
    }

    /// <summary>
    /// Validates generic server_cmd free text while rejecting control characters.
    /// </summary>
    public static bool IsValidServerCommandText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return !ContainsControlCharacters(value);
    }
}
