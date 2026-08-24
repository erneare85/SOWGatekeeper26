using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Settings;

/// <summary>
/// Validates loaded bot settings for structural and operational consistency.
/// </summary>
public sealed class BotSettingsValidator
{
    private const ulong MinIntervalMs = 1;
    private const ulong MaxIntervalMs = 4294967295;
    private const ulong MinRestartIntervalMs = 60UL * 60UL * 1000UL;
    private const ulong MinWorkshopIntervalMs = 60UL * 1000UL;
    private const ulong MinWorkshopRestartTimerMs = 60UL * 1000UL;
    private static readonly Regex StrictScheduleTimeRegex = new Regex(
        "^(?:[01][0-9]|2[0-3]):[0-5][0-9]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Validates settings and returns diagnostics without mutating persisted values.
    /// </summary>
    public IReadOnlyList<StartupDiagnostic> Validate(BotSettings settings)
    {
        List<StartupDiagnostic> diagnostics = new List<StartupDiagnostic>();

        if (settings.ServerScheduleSettings == null)
        {
            diagnostics.Add(Error("settings.server_schedule_settings.null", "ServerScheduleSettings", "ServerScheduleSettings is required."));
        }
        else
        {
            ValidateScheduleSettings(settings.ServerScheduleSettings, diagnostics);
        }

        if (settings.BotFeatureSettings == null)
        {
            diagnostics.Add(Error("settings.bot_feature_settings.null", "BotFeatureSettings", "BotFeatureSettings is required."));
        }

        if (settings.ServerLifecycleSettings == null)
        {
            diagnostics.Add(Error("settings.server_lifecycle_settings.null", "ServerLifecycleSettings", "ServerLifecycleSettings is required."));
        }
        else
        {
            ValidateLifecycleSettings(settings.ServerLifecycleSettings, diagnostics);
        }

        if (settings.ServerBackupSettings == null)
        {
            diagnostics.Add(Error("settings.server_backup_settings.null", "ServerBackupSettings", "ServerBackupSettings is required."));
        }
        else
        {
            ValidateBackupSettings(settings.ServerBackupSettings, diagnostics);
        }

        if (settings.ServerLogParserSettings == null)
        {
            diagnostics.Add(Error("settings.server_log_parser_settings.null", "ServerLogParserSettings", "ServerLogParserSettings is required."));
        }

        ValidatePrivilegedRoleIds(settings.PrivilegedRoleIds, diagnostics);
        ValidateChannelIds(settings, diagnostics);

        return diagnostics;
    }

    /// <summary>
    /// Returns true when onboarding is still required.
    /// </summary>
    public bool RequiresSetup(BotSettings settings)
    {
        return settings.GuildId == 0
            || settings.CommandChannelId == 0
            || settings.LogChannelId == 0
            || settings.PublicChannelId == 0;
    }

    private static void ValidateScheduleSettings(ServerScheduleSettings scheduleSettings, List<StartupDiagnostic> diagnostics)
    {
        string scheduleType = scheduleSettings.ServerRestartScheduleType ?? string.Empty;
        string normalizedType = scheduleType.Trim().ToLowerInvariant();

        if (normalizedType != "interval" && normalizedType != "time")
        {
            diagnostics.Add(Error(
                "settings.restart_schedule_type.invalid",
                "ServerScheduleSettings.ServerRestartScheduleType",
                "ServerRestartScheduleType must be \"interval\" or \"time\"."));
        }

        if (normalizedType == "interval")
        {
            if (scheduleSettings.ServerRestartSchedule == 0)
            {
                diagnostics.Add(Error(
                    "settings.restart_interval.zero",
                    "ServerScheduleSettings.ServerRestartSchedule",
                    "ServerRestartSchedule must be greater than zero when schedule type is interval."));
            }
            else if (scheduleSettings.ServerRestartSchedule < MinRestartIntervalMs)
            {
                diagnostics.Add(Error(
                    "settings.restart_interval.below_minimum",
                    "ServerScheduleSettings.ServerRestartSchedule",
                    "ServerRestartSchedule must be at least 60 minutes when schedule type is interval."));
            }
            else
            {
                ValidateInterval(
                    scheduleSettings.ServerRestartSchedule,
                    "ServerScheduleSettings.ServerRestartSchedule",
                    diagnostics,
                    "settings.restart_interval.invalid");
            }
        }

        if (normalizedType == "time")
        {
            if (scheduleSettings.ServerRestartTimes == null || scheduleSettings.ServerRestartTimes.Count == 0)
            {
                diagnostics.Add(Error(
                    "settings.restart_times.empty",
                    "ServerScheduleSettings.ServerRestartTimes",
                    "ServerRestartTimes must contain at least one HH:mm value when schedule type is time."));
            }
            else
            {
                foreach (string time in scheduleSettings.ServerRestartTimes)
                {
                    if (!TryParseStrictScheduleTimeValue(time, out _))
                    {
                        diagnostics.Add(Error(
                            "settings.restart_time.invalid",
                            "ServerScheduleSettings.ServerRestartTimes",
                            "Each restart time must use strict 24-hour HH:mm format."));
                        break;
                    }
                }
            }
        }

        if (scheduleSettings.WorkshopItemUpdateSchedule > 0)
        {
            if (scheduleSettings.WorkshopItemUpdateSchedule < MinWorkshopIntervalMs)
            {
                diagnostics.Add(Error(
                    "settings.workshop_update_interval.below_minimum",
                    "ServerScheduleSettings.WorkshopItemUpdateSchedule",
                    "WorkshopItemUpdateSchedule must be at least 1 minute when enabled."));
            }
            else
            {
                ValidateInterval(
                    scheduleSettings.WorkshopItemUpdateSchedule,
                    "ServerScheduleSettings.WorkshopItemUpdateSchedule",
                    diagnostics,
                    "settings.workshop_update_interval.invalid");
            }
        }

        if (scheduleSettings.WorkshopItemUpdateRestartTimer < MinWorkshopRestartTimerMs)
        {
            diagnostics.Add(Error(
                "settings.workshop_restart_timer.below_minimum",
                "ServerScheduleSettings.WorkshopItemUpdateRestartTimer",
                "WorkshopItemUpdateRestartTimer must be at least 1 minute."));
        }
    }

    private static void ValidateBackupSettings(ServerBackupSettings backupSettings, List<StartupDiagnostic> diagnostics)
    {
        if (!backupSettings.IsRetentionCountValid())
        {
            diagnostics.Add(Error(
                "settings.backup.retention_count.out_of_range",
                "ServerBackupSettings.RetentionCount",
                "RetentionCount is outside the supported range."));
        }

        try
        {
            string backupDirectoryPath = ServerBackupSettings.ResolveNormalizedBackupDirectoryPath(backupSettings);
            SystemServerSnapshotFileSystem.Production.EnsureBackupDirectoryPathAccessible(backupDirectoryPath);
        }
        catch (Exception)
        {
            diagnostics.Add(Error(
                "settings.backup.directory.invalid",
                "ServerBackupSettings.BackupDirectory",
                "BackupDirectory could not be normalized to a valid path."));
        }
    }

    private static void ValidateLifecycleSettings(ServerLifecycleSettings lifecycleSettings, List<StartupDiagnostic> diagnostics)
    {
        if (lifecycleSettings.GracefulStopTimeoutSeconds < ServerLifecycleSettings.MinGracefulStopTimeoutSeconds
            || lifecycleSettings.GracefulStopTimeoutSeconds > ServerLifecycleSettings.MaxGracefulStopTimeoutSeconds)
        {
            diagnostics.Add(Error(
                "settings.lifecycle.graceful_stop_timeout.out_of_range",
                "ServerLifecycleSettings.GracefulStopTimeoutSeconds",
                "GracefulStopTimeoutSeconds is outside the supported range."));
        }

        if (lifecycleSettings.StartConfirmationSeconds < ServerLifecycleSettings.MinStartConfirmationSeconds
            || lifecycleSettings.StartConfirmationSeconds > ServerLifecycleSettings.MaxStartConfirmationSeconds)
        {
            diagnostics.Add(Error(
                "settings.lifecycle.start_confirmation.out_of_range",
                "ServerLifecycleSettings.StartConfirmationSeconds",
                "StartConfirmationSeconds is outside the supported range."));
        }
    }

    private static void ValidatePrivilegedRoleIds(List<ulong> privilegedRoleIds, List<StartupDiagnostic> diagnostics)
    {
        if (privilegedRoleIds == null)
        {
            diagnostics.Add(Error(
                "settings.privileged_role_ids.null",
                "PrivilegedRoleIds",
                "PrivilegedRoleIds cannot be null."));
            return;
        }

        HashSet<ulong> seen = new HashSet<ulong>();
        foreach (ulong roleId in privilegedRoleIds)
        {
            if (roleId == 0)
            {
                diagnostics.Add(Error(
                    "settings.privileged_role_ids.invalid",
                    "PrivilegedRoleIds",
                    "PrivilegedRoleIds cannot contain zero."));
            }
            else if (!seen.Add(roleId))
            {
                diagnostics.Add(Error(
                    "settings.privileged_role_ids.duplicate",
                    "PrivilegedRoleIds",
                    "PrivilegedRoleIds cannot contain duplicates."));
            }
        }
    }

    private static void ValidateChannelIds(BotSettings settings, List<StartupDiagnostic> diagnostics)
    {
        List<ulong> configured = new List<ulong>();
        if (settings.CommandChannelId != 0)
            configured.Add(settings.CommandChannelId);
        if (settings.LogChannelId != 0)
            configured.Add(settings.LogChannelId);
        if (settings.PublicChannelId != 0)
            configured.Add(settings.PublicChannelId);

        if (configured.Count != configured.Distinct().Count())
        {
            diagnostics.Add(Error(
                "settings.channel_ids.duplicate",
                "ChannelIds",
                "Command, log and public channel IDs must be unique when configured."));
        }
    }

    private static void ValidateInterval(ulong value, string field, List<StartupDiagnostic> diagnostics, string code)
    {
        if (value < MinIntervalMs || value > MaxIntervalMs)
            diagnostics.Add(Error(code, field, "Schedule interval is outside the supported range."));
    }

    /// <summary>
    /// Parses strict 24-hour HH:mm schedule times.
    /// </summary>
    public static bool TryParseStrictScheduleTime(string value, out string normalizedTime)
    {
        normalizedTime = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string trimmed = value.Trim();
        if (!StrictScheduleTimeRegex.IsMatch(trimmed))
            return false;

        normalizedTime = trimmed;
        return true;
    }

    private static bool TryParseStrictScheduleTimeValue(string value, out TimeSpan time)
    {
        time = default;
        if (!TryParseStrictScheduleTime(value, out string normalized))
            return false;

        string[] parts = normalized.Split(':');
        time = new TimeSpan(int.Parse(parts[0]), int.Parse(parts[1]), 0);
        return true;
    }

    private static StartupDiagnostic Error(string code, string field, string message)
    {
        return new StartupDiagnostic(
            StartupDiagnosticCategory.Settings,
            StartupDiagnosticSeverity.Error,
            code,
            field,
            message);
    }
}
