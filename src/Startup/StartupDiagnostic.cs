using System;

/// <summary>
/// Typed startup diagnostic with a safe operational message.
/// </summary>
public sealed class StartupDiagnostic
{
    public StartupDiagnostic(
        StartupDiagnosticCategory category,
        StartupDiagnosticSeverity severity,
        string code,
        string fieldOrComponent,
        string safeMessage,
        Exception technicalException = null)
    {
        Category = category;
        Severity = severity;
        Code = code ?? throw new ArgumentNullException(nameof(code));
        FieldOrComponent = fieldOrComponent ?? string.Empty;
        SafeMessage = safeMessage ?? throw new ArgumentNullException(nameof(safeMessage));
        TechnicalException = technicalException;
    }

    public StartupDiagnosticCategory Category { get; }

    public StartupDiagnosticSeverity Severity { get; }

    /// <summary>Stable machine-readable code.</summary>
    public string Code { get; }

    /// <summary>Settings field or component name affected.</summary>
    public string FieldOrComponent { get; }

    /// <summary>Safe message suitable for console output.</summary>
    public string SafeMessage { get; }

    /// <summary>Optional technical exception for secure file logging only.</summary>
    public Exception TechnicalException { get; }
}
