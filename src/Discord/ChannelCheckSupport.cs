using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Discord.WebSocket;

/// <summary>
/// Evaluates configured Discord channels without side effects.
/// </summary>
public sealed class ChannelCheckEvaluation
{
    public ChannelCheckOutcome Outcome { get; set; }

    public ulong GuildIdToSet { get; set; }

    public bool ShouldPersistGuildId { get; set; }

    public bool CommandMissing { get; set; }

    public bool LogMissing { get; set; }

    public bool PublicMissing { get; set; }

    public List<string> Issues { get; } = new List<string>();

    public SocketGuild Guild { get; set; }

    public SocketTextChannel NoticeChannel { get; set; }
}

/// <summary>
/// Best-effort persistence for channel-check corrections.
/// </summary>
public static class ChannelCheckPersistence
{
    /// <summary>
    /// Optional test hook to simulate persistence failures.
    /// </summary>
    internal static Func<bool> TryPersistHook { get; set; }

    /// <summary>
    /// Persists corrected settings without throwing.
    /// </summary>
    public static bool TryPersist(ChannelCheckEvaluation evaluation)
    {
        if (evaluation == null || (!evaluation.ShouldPersistGuildId
            && !evaluation.CommandMissing
            && !evaluation.LogMissing
            && !evaluation.PublicMissing))
        {
            return true;
        }

        if (TryPersistHook != null)
            return TryPersistHook();

        try
        {
            if (evaluation.ShouldPersistGuildId)
                Application.BotSettings.GuildId = evaluation.GuildIdToSet;

            Application.BotSettings.Save();
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Best-effort onboarding notifications for channel setup.
/// </summary>
public static class ChannelCheckNotifier
{
    /// <summary>
    /// Optional test hook to simulate notification failures.
    /// </summary>
    internal static Func<string, Task<bool>> SendMessageHook { get; set; }

    /// <summary>
    /// Sends onboarding warnings without throwing.
    /// </summary>
    public static async Task<IReadOnlyList<string>> TryNotifySetupRequiredAsync(ChannelCheckEvaluation evaluation)
    {
        List<string> warnings = new List<string>();
        if (evaluation?.NoticeChannel == null)
            return warnings;

        if (!await TrySendAsync(evaluation.NoticeChannel, "warn_bot_conf_cmd_chan", evaluation.CommandMissing))
            warnings.Add("notify.command_failed");
        if (!await TrySendAsync(evaluation.NoticeChannel, "warn_bot_conf_log_chan", evaluation.LogMissing))
            warnings.Add("notify.log_failed");
        if (!await TrySendAsync(evaluation.NoticeChannel, "warn_bot_conf_pub_chan", evaluation.PublicMissing))
            warnings.Add("notify.public_failed");

        try
        {
            Console.WriteLine(Localization.Get("warn_console_missing_conf").KeyFormat(("repo_url", Application.BotRepoURL)));
        }
        catch
        {
            warnings.Add("notify.console_failed");
        }

        if (!await TrySendAsync(evaluation.NoticeChannel, "warn_bot_wont_accept_cmd", true))
            warnings.Add("notify.summary_failed");

        return warnings;
    }

    private static async Task<bool> TrySendAsync(
        SocketTextChannel channel,
        string localizationKey,
        bool shouldSend)
    {
        if (!shouldSend)
            return true;

        try
        {
            if (SendMessageHook != null)
                return await SendMessageHook(localizationKey);

            await channel.SendMessageAsync(Localization.Get(localizationKey));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
