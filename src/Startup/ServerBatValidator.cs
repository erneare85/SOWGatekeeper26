using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// Read-only validation and parsing for server.bat without modifying the file.
/// </summary>
public sealed class ServerBatValidator
{
    private readonly Func<string> defaultBasePathProvider;

    /// <summary>
    /// Creates a validator with an optional default base-path provider for tests.
    /// </summary>
    public ServerBatValidator(Func<string> defaultBasePathProvider = null)
    {
        this.defaultBasePathProvider = defaultBasePathProvider ?? GetDefaultZomboidBasePath;
    }

    /// <summary>
    /// Validates server.bat and derives the Project Zomboid user home path.
    /// </summary>
    public ServerBatValidationResult Validate(string serverBatPath)
    {
        List<StartupDiagnostic> diagnostics = new List<StartupDiagnostic>();

        if (!File.Exists(serverBatPath))
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.missing",
                "server.bat",
                "The server.bat file was not found in the bot directory."));
            return ServerBatValidationResult.Invalid(diagnostics);
        }

        byte[] originalBytes;
        try
        {
            originalBytes = File.ReadAllBytes(serverBatPath);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.unreadable",
                "server.bat",
                "The server.bat file could not be read.",
                ex));
            return ServerBatValidationResult.Invalid(diagnostics);
        }

        string[] lines;
        try
        {
            lines = ReadAllLinesPreservingContent(originalBytes);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.parse_failed",
                "server.bat",
                "The server.bat file could not be parsed safely.",
                ex));
            return ServerBatValidationResult.Invalid(diagnostics);
        }

        bool pauseFound = false;
        bool javaInvocationFound = false;
        bool invalidOverrideFound = false;
        HashSet<string> normalizedOverrides = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Trim().Equals("pause", StringComparison.OrdinalIgnoreCase))
            {
                pauseFound = true;
                continue;
            }

            if (!LooksLikeJavaInvocation(line))
                continue;

            javaInvocationFound = true;

            UserHomeExtractionResult extraction = ExtractUserHome(line);
            if (extraction.Status == UserHomeExtractionStatus.NotPresent)
                continue;

            if (extraction.Status == UserHomeExtractionStatus.Invalid)
            {
                invalidOverrideFound = true;
                continue;
            }

            normalizedOverrides.Add(NormalizeBasePath(extraction.Value));
        }

        if (pauseFound)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Warning,
                "server_bat.pause_present",
                "server.bat",
                "server.bat contains a pause command. It was not modified; remove pause manually if startup hangs."));
        }

        if (!javaInvocationFound)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.no_java_invocation",
                "server.bat",
                "Could not find a recognized Project Zomboid Java invocation in server.bat."));
            return ServerBatValidationResult.Invalid(diagnostics, originalBytes);
        }

        if (invalidOverrideFound)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.user_home_invalid",
                "server.bat",
                "A -Duser.home override in server.bat is empty or malformed."));
            return ServerBatValidationResult.Invalid(diagnostics, originalBytes);
        }

        if (normalizedOverrides.Count > 1)
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.ServerBat,
                StartupDiagnosticSeverity.Error,
                "server_bat.user_home_ambiguous",
                "server.bat",
                "server.bat contains multiple different -Duser.home overrides."));
            return ServerBatValidationResult.Invalid(diagnostics, originalBytes);
        }

        string resolvedBasePath = normalizedOverrides.Count == 1
            ? normalizedOverrides.FirstValue()
            : defaultBasePathProvider();

        if (string.IsNullOrWhiteSpace(resolvedBasePath))
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.Environment,
                StartupDiagnosticSeverity.Error,
                "environment.base_path_missing",
                "ServerPath.BasePath",
                "The default Project Zomboid user home directory could not be resolved."));
            return ServerBatValidationResult.Invalid(diagnostics, originalBytes);
        }

        if (!Directory.Exists(resolvedBasePath))
        {
            diagnostics.Add(new StartupDiagnostic(
                StartupDiagnosticCategory.Environment,
                StartupDiagnosticSeverity.Error,
                "environment.base_path_missing",
                "ServerPath.BasePath",
                "The Project Zomboid user home directory does not exist."));
            return ServerBatValidationResult.Invalid(diagnostics, originalBytes);
        }

        return ServerBatValidationResult.Valid(resolvedBasePath, diagnostics, originalBytes, pauseFound);
    }

    /// <summary>
    /// Returns the historical default Zomboid profile path.
    /// </summary>
    public static string GetDefaultZomboidBasePath()
    {
        string profilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string zomboidPath = Path.Combine(profilePath, "Zomboid");
        if (!zomboidPath.EndsWith("\\", StringComparison.Ordinal))
            zomboidPath += "\\";

        return zomboidPath;
    }

    private static string[] ReadAllLinesPreservingContent(byte[] bytes)
    {
        string content = Encoding.UTF8.GetString(bytes);
        return content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private static bool LooksLikeJavaInvocation(string line)
    {
        return line.IndexOf(@".\jre64\bin\java.exe", StringComparison.OrdinalIgnoreCase) >= 0
            || line.IndexOf("zomboid.steam", StringComparison.OrdinalIgnoreCase) >= 0
            || line.IndexOf("-Xms", StringComparison.OrdinalIgnoreCase) >= 0
            || line.IndexOf("-Xmx", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static UserHomeExtractionResult ExtractUserHome(string line)
    {
        int markerIndex = line.IndexOf("user.home", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
            return UserHomeExtractionResult.NotPresent();

        int equalsIndex = line.IndexOf('=', markerIndex);
        if (equalsIndex < 0)
            return UserHomeExtractionResult.Invalid();

        string rawValue = line.Substring(equalsIndex + 1).TrimStart();
        if (rawValue.Length == 0 || rawValue[0] == '-')
            return UserHomeExtractionResult.Invalid();

        if (rawValue[0] == '"')
        {
            int closingQuote = rawValue.IndexOf('"', 1);
            if (closingQuote < 0)
                return UserHomeExtractionResult.Invalid();

            string quoted = rawValue.Substring(1, closingQuote - 1).Trim();
            return string.IsNullOrWhiteSpace(quoted)
                ? UserHomeExtractionResult.Invalid()
                : UserHomeExtractionResult.Found(quoted);
        }

        int spaceIndex = rawValue.IndexOf(' ');
        if (spaceIndex >= 0)
            rawValue = rawValue.Substring(0, spaceIndex);

        rawValue = rawValue.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(rawValue)
            ? UserHomeExtractionResult.Invalid()
            : UserHomeExtractionResult.Found(rawValue);
    }

    private static string NormalizeBasePath(string userHome)
    {
        string basePath = userHome.Trim().TrimEnd('\\', '/');
        if (!basePath.EndsWith("\\", StringComparison.Ordinal))
            basePath += "\\";

        string zomboidPath = basePath + "Zomboid\\";
        if (Directory.Exists(zomboidPath))
            return zomboidPath;

        return basePath;
    }

    private enum UserHomeExtractionStatus
    {
        NotPresent,
        Found,
        Invalid
    }

    private sealed class UserHomeExtractionResult
    {
        private UserHomeExtractionResult(UserHomeExtractionStatus status, string value)
        {
            Status = status;
            Value = value;
        }

        public UserHomeExtractionStatus Status { get; }

        public string Value { get; }

        public static UserHomeExtractionResult NotPresent()
        {
            return new UserHomeExtractionResult(UserHomeExtractionStatus.NotPresent, null);
        }

        public static UserHomeExtractionResult Found(string value)
        {
            return new UserHomeExtractionResult(UserHomeExtractionStatus.Found, value);
        }

        public static UserHomeExtractionResult Invalid()
        {
            return new UserHomeExtractionResult(UserHomeExtractionStatus.Invalid, null);
        }
    }
}

internal static class HashSetStringExtensions
{
    public static string FirstValue(this HashSet<string> values)
    {
        foreach (string value in values)
            return value;

        return null;
    }
}

/// <summary>
/// Result of read-only server.bat validation.
/// </summary>
public sealed class ServerBatValidationResult
{
    private ServerBatValidationResult(
        bool isValid,
        string resolvedBasePath,
        IReadOnlyList<StartupDiagnostic> diagnostics,
        byte[] originalBytes,
        bool pauseFound)
    {
        IsValid = isValid;
        ResolvedBasePath = resolvedBasePath;
        Diagnostics = diagnostics ?? new StartupDiagnostic[0];
        OriginalBytes = originalBytes;
        PauseFound = pauseFound;
    }

    public bool IsValid { get; }

    public string ResolvedBasePath { get; }

    public IReadOnlyList<StartupDiagnostic> Diagnostics { get; }

    public byte[] OriginalBytes { get; }

    public bool PauseFound { get; }

    public static ServerBatValidationResult Valid(
        string resolvedBasePath,
        IReadOnlyList<StartupDiagnostic> diagnostics,
        byte[] originalBytes,
        bool pauseFound)
    {
        return new ServerBatValidationResult(true, resolvedBasePath, diagnostics, originalBytes, pauseFound);
    }

    public static ServerBatValidationResult Invalid(IReadOnlyList<StartupDiagnostic> diagnostics, byte[] originalBytes = null)
    {
        return new ServerBatValidationResult(false, null, diagnostics, originalBytes, false);
    }
}
