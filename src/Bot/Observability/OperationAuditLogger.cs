using System;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

/// <summary>
/// Writes structured JSON Lines audit records through the shared logger core.
/// </summary>
public static class OperationAuditLogger
{
    /// <summary>
    /// Optional test hook for captured audit lines.
    /// </summary>
    internal static Action<string> AuditSink { get; set; }

    /// <summary>
    /// Records an operation outcome without exposing secrets or raw command content.
    /// </summary>
    public static void LogOperationOutcome(
        string operation,
        string outcome,
        string source = null,
        string failureCategory = null,
        string actor = null,
        ulong? guildId = null,
        ulong? channelId = null,
        int? freeTextLength = null)
    {
        OperationCorrelationScope scope = OperationCorrelationContext.Current;
        string json = BuildJsonLine(
            scope?.CorrelationId ?? OperationCorrelationContext.CreateCorrelationId(),
            source ?? scope?.Source ?? "internal",
            operation ?? scope?.Operation ?? "unknown",
            outcome,
            failureCategory,
            actor ?? scope?.Actor,
            guildId ?? scope?.GuildId,
            channelId ?? scope?.ChannelId,
            freeTextLength);

        try
        {
            if (AuditSink != null)
            {
                AuditSink(json);
                return;
            }

            LoggerCore.AppendJsonLine(Logger.LogFile, json);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Best-effort audit logging that never replaces the caller's primary outcome.
    /// </summary>
    public static void TryLogOperationOutcome(
        string operation,
        string outcome,
        string source = null,
        string failureCategory = null,
        string actor = null,
        ulong? guildId = null,
        ulong? channelId = null,
        int? freeTextLength = null)
    {
        try
        {
            LogOperationOutcome(operation, outcome, source, failureCategory, actor, guildId, channelId, freeTextLength);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Builds one JSON audit line with Newtonsoft serialization for stable escaping.
    /// </summary>
    internal static string BuildJsonLine(
        string correlationId,
        string source,
        string operation,
        string outcome,
        string failureCategory,
        string actor,
        ulong? guildId,
        ulong? channelId,
        int? freeTextLength)
    {
        JObject evt = new JObject
        {
            ["timestamp"] = LoggerCore.GetCurrentTimestamp().ToString("o", CultureInfo.InvariantCulture),
            ["correlation_id"] = NormalizeRequired(correlationId, "correlation_id"),
            ["source"] = NormalizeRequired(source, "source"),
            ["operation"] = NormalizeRequired(operation, "operation"),
            ["outcome"] = NormalizeRequired(outcome, "outcome")
        };

        if (!string.IsNullOrWhiteSpace(failureCategory))
            evt["failure_category"] = failureCategory.Trim();

        if (!string.IsNullOrWhiteSpace(actor))
            evt["actor"] = actor.Trim();

        // Discord snowflakes are persisted as strings to avoid JSON numeric precision loss.
        if (guildId.HasValue)
            evt["guild_id"] = guildId.Value.ToString(CultureInfo.InvariantCulture);

        if (channelId.HasValue)
            evt["channel_id"] = channelId.Value.ToString(CultureInfo.InvariantCulture);

        if (freeTextLength.HasValue)
            evt["free_text_length"] = freeTextLength.Value;

        return evt.ToString(Formatting.None);
    }

    private static string NormalizeRequired(string value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Audit field '" + fieldName + "' must be a non-empty string.", fieldName);

        return value.Trim();
    }
}
