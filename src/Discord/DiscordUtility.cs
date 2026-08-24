using Discord;
using Discord.Commands;
using Discord.WebSocket;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

public static class DiscordUtility
{
    public const string DiscordBotTokenFile = "./bot_token.txt";

    static string discordBotToken = null;
    static readonly DiscordTokenSource tokenSource = new DiscordTokenSource(DiscordBotTokenFile);
    static Dictionary<string, List<KeyValuePair<string, string>>> commandList = new Dictionary<string, List<KeyValuePair<string, string>>>();

    /// <summary>
    /// Caches a token resolved during startup preflight.
    /// </summary>
    public static void CacheResolvedToken(string token)
    {
        discordBotToken = token;
    }

    /// <summary>
    /// Returns the cached Discord bot token.
    /// Precedence: <c>EB_DISCORD_BOT_TOKEN</c> environment variable, then legacy <c>bot_token.txt</c>.
    /// The environment value is never written to disk.
    /// </summary>
    public static string GetToken()
    {
        if(discordBotToken != null) return discordBotToken;

        discordBotToken = tokenSource.Resolve();
        return discordBotToken;
    }

    public static SocketTextChannel GetTextChannelById(ulong id)
    {
        if (Application.Client?.Guilds == null || Application.Client.Guilds.Count == 0)
            return null;

        var guild = Application.Client.Guilds.ElementAt(0);
        if(guild == null) return null;

        var textChannel = guild.GetTextChannel(id);

        return textChannel;
    }

    /// <summary>
    /// Resets startup-owned Discord utility state for repeatable host runs.
    /// </summary>
    internal static void ResetStartupState()
    {
        commandList.Clear();
    }

    /// <summary>
    /// Evaluates configured channels without persistence or notifications.
    /// </summary>
    internal static ChannelCheckEvaluation EvaluateChannels()
    {
        ChannelCheckEvaluation evaluation = new ChannelCheckEvaluation
        {
            Outcome = ChannelCheckOutcome.Complete
        };

        if (Application.Client?.Guilds == null || Application.Client.Guilds.Count < 1)
        {
            evaluation.Outcome = ChannelCheckOutcome.NoGuild;
            return evaluation;
        }

        SocketGuild guild = Application.Client.Guilds.ElementAt(0);
        evaluation.Guild = guild;

        if (Application.BotSettings.GuildId == 0)
        {
            evaluation.ShouldPersistGuildId = true;
            evaluation.GuildIdToSet = guild.Id;
        }

        if (guild.TextChannels.Count < 1)
        {
            evaluation.Outcome = ChannelCheckOutcome.NoChannels;
            return evaluation;
        }

        evaluation.NoticeChannel = guild.TextChannels.ElementAt(0);
        evaluation.CommandMissing = Application.BotSettings.CommandChannelId == 0;
        evaluation.LogMissing = Application.BotSettings.LogChannelId == 0;
        evaluation.PublicMissing = Application.BotSettings.PublicChannelId == 0;

        if (!evaluation.CommandMissing && guild.GetTextChannel(Application.BotSettings.CommandChannelId) == null)
        {
            Application.BotSettings.CommandChannelId = 0;
            evaluation.CommandMissing = true;
            evaluation.Issues.Add("command");
        }

        if (!evaluation.LogMissing && guild.GetTextChannel(Application.BotSettings.LogChannelId) == null)
        {
            Application.BotSettings.LogChannelId = 0;
            evaluation.LogMissing = true;
            evaluation.Issues.Add("log");
        }

        if (!evaluation.PublicMissing && guild.GetTextChannel(Application.BotSettings.PublicChannelId) == null)
        {
            Application.BotSettings.PublicChannelId = 0;
            evaluation.PublicMissing = true;
            evaluation.Issues.Add("public");
        }

        if (evaluation.CommandMissing || evaluation.LogMissing || evaluation.PublicMissing)
            evaluation.Outcome = ChannelCheckOutcome.SetupRequired;

        return evaluation;
    }

    /// <summary>
    /// Validates configured channels after Ready without announcing operational availability.
    /// </summary>
    public static async Task<ChannelCheckResult> CheckChannelsAsync()
    {
        ChannelCheckEvaluation evaluation = EvaluateChannels();
        if (evaluation.Outcome == ChannelCheckOutcome.NoGuild)
            return new ChannelCheckResult(ChannelCheckOutcome.NoGuild);

        if (evaluation.Outcome == ChannelCheckOutcome.NoChannels)
            return new ChannelCheckResult(ChannelCheckOutcome.NoChannels);

        if (evaluation.Outcome == ChannelCheckOutcome.Complete)
            return new ChannelCheckResult(ChannelCheckOutcome.Complete);

        List<string> warnings = new List<string>();
        if (!ChannelCheckPersistence.TryPersist(evaluation))
            warnings.Add("persist.failed");

        warnings.AddRange(await ChannelCheckNotifier.TryNotifySetupRequiredAsync(evaluation));
        return new ChannelCheckResult(ChannelCheckOutcome.SetupRequired, evaluation.Issues, warnings);
    }

    /// <summary>
    /// Announces operational availability as a best-effort side effect.
    /// </summary>
    public static async Task<bool> TryAnnounceOperationalAvailabilityAsync()
    {
        try
        {
            if (Application.BotSettings.LogChannelId == 0)
                return false;

            SocketTextChannel textChannel = GetTextChannelById(Application.BotSettings.LogChannelId);
            if (textChannel == null)
                return false;

            await textChannel.SendMessageAsync(
                Localization.Get("info_bot_started").KeyFormat(
                    ("bot_name", Application.BotDisplayName),
                    ("version", Application.BotVersion)));
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Obsolete("Use CheckChannelsAsync and TryAnnounceOperationalAvailabilityAsync.")]
    public static async Task DoChannelCheck(bool announceOperationalAvailability = true)
    {
        ChannelCheckResult result = await CheckChannelsAsync();
        if (announceOperationalAvailability && result.IsOperational)
            await TryAnnounceOperationalAvailabilityAsync();
    }

    public static void OrganizeCommands()
    {
        commandList.Clear();
        List<CommandInfo> commands = Application.Commands.Commands.ToList();

        foreach(CommandInfo command in commands)
        {
            if(command.Remarks == "skip")
                continue;

            string moduleName = command.Module.Name;

            if(!commandList.ContainsKey(moduleName))
                commandList.Add(moduleName, new List<KeyValuePair<string, string>>());

            commandList[moduleName].Add(new KeyValuePair<string, string>("!"+command.Name, command.Summary ?? Localization.Get("gen_no_desc") + "\n"));
        }
    }

    public static string GetCommandModuleName(string command)
    {
        if(commandList == null) return string.Empty;

        foreach(KeyValuePair<string, List<KeyValuePair<string, string>>> commandModule in commandList)
        {
            foreach(KeyValuePair<string, string> commandPair in commandModule.Value)
            {
                if(commandPair.Key == command)
                    return commandModule.Key;
            }
        }

        return string.Empty;
    }

    public static Dictionary<string, List<KeyValuePair<string, string>>> GetCommandModuleList(string command)
    {
        if(commandList == null) return null;

        var foundCommandList = new Dictionary<string, List<KeyValuePair<string, string>>>();

        foreach(KeyValuePair<string, List<KeyValuePair<string, string>>> commandModule in commandList)
        {
            foreach(KeyValuePair<string, string> commandPair in commandModule.Value)
            {
                if(commandPair.Key == command)
                    foundCommandList.Add(commandModule.Key, commandModule.Value);
            }
        }

        return foundCommandList.Count > 0 ? foundCommandList : null;
    }

    public static List<KeyValuePair<string, string>> GetCommandModule(string moduleName)
    {
        if(!commandList.ContainsKey(moduleName))
            return null;

        return commandList[moduleName];
    }

    public static ulong GetChannelIdOfCommandModule(string moduleName)
    {
        switch(moduleName)
        {
            case "AdminCommands":    return Application.BotSettings.CommandChannelId;
            case "PZServerCommands": return Application.BotSettings.CommandChannelId;
            case "BotCommands":      return Application.BotSettings.CommandChannelId;
            case "UserCommands":     return Application.BotSettings.PublicChannelId;
        }

        return 0;
    }

    public static string GetCommandModuleOfChannelId(ulong channelId)
    {
        if(channelId == Application.BotSettings.CommandChannelId) return "AdminCommands";
        if(channelId == Application.BotSettings.PublicChannelId)  return "UserCommands";

        return string.Empty;
    }

    public static async Task SendEmbeddedMessage(ISocketMessageChannel channel, List<KeyValuePair<string, string>> dataList)
    {
        if(dataList == null) return;

        EmbedBuilder embedBuilder  = new EmbedBuilder();
        int totalData      = dataList.Count;
        int fullCycleCount = 0;
        int counter        = 0;

        foreach(KeyValuePair<string, string> dataPair in dataList)
        {
            embedBuilder.AddField(dataPair.Key, dataPair.Value);
            counter++;

            if(counter == 25
            || counter + (25 * fullCycleCount) == totalData)
            {
                await channel.SendMessageAsync("", false, embedBuilder.Build());

                if(counter == 25)
                    embedBuilder = new EmbedBuilder();

                counter = 0;
                fullCycleCount++;
            }
        }
    }
}
