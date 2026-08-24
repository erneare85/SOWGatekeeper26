using Discord.Commands;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

[RequireContext(ContextType.Guild)]
[RequireBotAdmin]
public class PZServerCommands : ModuleBase<SocketCommandContext>
{
    private readonly AddUserCommandFlow addUserCommandFlow = new AddUserCommandFlow();
    private readonly ServerLifecycleDiscordPresenter lifecyclePresenter = new ServerLifecycleDiscordPresenter();
    private readonly PzServerCommandPresenter pzServerCommandPresenter = new PzServerCommandPresenter();
    private readonly ManualRestartCommandFlow manualRestartCommandFlow = new ManualRestartCommandFlow();
    private readonly ManualRestartDiscordPresenter manualRestartPresenter = new ManualRestartDiscordPresenter();
    private readonly ManualRestartPreconditionPresenter manualRestartPreconditionPresenter = new ManualRestartPreconditionPresenter();

    [Command("server_cmd")]
    [Summary("Allows you to send inputs to the server console. (!server_cmd <text>)")]
    public async Task ServerCommand(params string[] strList)
    {
        string commandText = string.Join(" ", strList ?? Array.Empty<string>());
        await PresentPzCommandAsync(
            "server_cmd",
            () => ServerUtility.Commands.ServerCommand(commandText),
            commandText.Length,
            PzCommandSensitiveData.CollectKnownSecrets(commandText));
    }

    [Command("server_msg")]
    [Summary("Broadcasts a message to all players in the server. (!server_msg \"<message>\")")]
    public async Task ServerMessage(string message)
    {
        await PresentPzCommandAsync(
            "server_msg",
            () => ServerUtility.Commands.ServerMsg(message),
            knownSecrets: PzCommandSensitiveData.CollectKnownSecrets(message));
    }

    [Command("start_server")]
    [Summary("Starts the server. (!start_server)")]
    public async Task StartServer()
    {
        using (CreateCorrelationScope("start_server"))
        {
            ServerLifecycleResult result = await ServerUtility.Lifecycle.StartAsync();
            await PresentLifecycleResultAsync(result, "start", "start_server");
            if (result.IsSuccess)
                TryWriteLifecycleTextLog("start_server", Context.User.ToString());
        }
    }

    [Command("stop_server")]
    [Summary("Saves and stops the server. (!stop_server)")]
    public async Task StopServer()
    {
        using (CreateCorrelationScope("stop_server"))
        {
            ServerLifecycleResult result = await ServerUtility.Lifecycle.StopAsync();
            await PresentLifecycleResultAsync(result, "stop", "stop_server");
            if (result.IsSuccess)
                TryWriteLifecycleTextLog("stop_server", Context.User.ToString());
        }
    }

    [Command("restart_server")]
    [Summary("Restarts the server. (!restart_server)")]
    public async Task RestartServer()
    {
        using (CreateCorrelationScope("restart_server"))
        {
            ServerLifecycleResult result = await ServerUtility.Lifecycle.RestartAsync();
            await PresentLifecycleResultAsync(result, "restart", "restart_server");
            if (result.IsSuccess)
                TryWriteLifecycleTextLog("restart_server", Context.User.ToString());
        }
    }

    [Command("initiate_restart")]
    [Summary("Initiates a restart. (!initiate_restart <minutes until restart>)")]
    public async Task InitiateRestart(uint minutes)
    {
        using (CreateCorrelationScope("initiate_restart"))
        {
            if (minutes == 0)
            {
                await PresentManualRestartPreconditionAsync("initiate_restart", "invalid_input", "disc_cmd_initiate_restart_warn_min");
                return;
            }

            if (!ServerUtility.IsServerRunning())
            {
                await PresentManualRestartPreconditionAsync("initiate_restart", "server_not_running", "warn_server_not_running");
                return;
            }

            ManualRestartCommandFlow.RestartOperationResult operationResult = manualRestartCommandFlow.ExecuteInitiate(
                () => ServerUtility.InitiateServerRestart(minutes * (60 * 1000)),
                restartMinutes => Localization.Get("disc_cmd_initiate_restart_info_server_msg").KeyFormat(("minutes", restartMinutes)),
                ServerUtility.Commands.ServerMsg);
            await PresentManualRestartResultAsync(operationResult, "initiate_restart", operationResult.RestartInMinutes, minutes);
        }
    }

    [Command("abort_restart")]
    [Summary("Aborts an upcoming restart. Works both with restart schedule and manual initiated restart. (!abort_restart)")]
    public async Task AbortRestart()
    {
        using (CreateCorrelationScope("abort_restart"))
        {
            if (!ServerUtility.IsServerRunning())
            {
                await PresentManualRestartPreconditionAsync("abort_restart", "server_not_running", "warn_server_not_running");
                return;
            }

            ManualRestartCommandFlow.RestartOperationResult operationResult = manualRestartCommandFlow.ExecuteAbort(
                () =>
                {
                    if (Application.BotSettings.ServerScheduleSettings.ServerRestartScheduleType.ToLower() == "time")
                        ServerUtility.AbortNextTimedServerRestart = true;
                    else
                        ServerUtility.ResetServerRestartInterval();
                },
                () => Localization.Get("disc_cmd_abort_restart_ok_disc"),
                ServerUtility.Commands.ServerMsg);
            await PresentManualRestartResultAsync(operationResult, "abort_restart");
        }
    }

    [Command("save_server")]
    [Summary("Saves the current world. (!save_server)")]
    public async Task SaveServer()
    {
        using (CreateCorrelationScope("save_server"))
        {
            ServerLifecycleResult result = await ServerUtility.Lifecycle.SaveAsync();
            await PresentLifecycleResultAsync(result, "save", "save_server");
            if (result.IsSuccess)
                TryWriteLifecycleTextLog("save_server", Context.User.ToString());
        }
    }

    private Task PresentManualRestartPreconditionAsync(string operation, string outcome, string messageKey)
    {
        return manualRestartPreconditionPresenter.PresentAsync(
            operation,
            outcome,
            messageKey,
            () => Context.Message.AddReactionAsync(EmojiList.RedCross),
            message => Context.Channel.SendMessageAsync(message),
            Context.User.ToString(),
            Context.Guild?.Id,
            Context.Channel?.Id);
    }

    /// <summary>
    /// Presents manual restart results with primary success and optional auxiliary warnings.
    /// </summary>
    private Task PresentManualRestartResultAsync(
        ManualRestartCommandFlow.RestartOperationResult result,
        string operation,
        uint? restartInMinutes = null,
        uint? requestedMinutes = null)
    {
        return manualRestartPresenter.PresentAsync(
            result,
            operation,
            restartInMinutes,
            () => Context.Message.AddReactionAsync(EmojiList.GreenCheck),
            () => Context.Message.AddReactionAsync(EmojiList.RedCross),
            message => Context.Channel.SendMessageAsync(message),
            () => Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_restart_auxiliary_warning")),
            () =>
            {
                if (operation == "initiate_restart" && requestedMinutes.HasValue)
                {
                    Logger.WriteLog(string.Format(
                        "[PZServerCommand - initiate_restart] Caller: {0}, Params: {1}",
                        Context.User.ToString(),
                        requestedMinutes.Value));
                }
                else if (operation == "abort_restart")
                {
                    Logger.WriteLog(string.Format(
                        "[PZServerCommand - abort_restart] Caller: {0}",
                        Context.User.ToString()));
                }
            },
            Context.User.ToString(),
            Context.Guild?.Id,
            Context.Channel?.Id,
            requestedMinutes);
    }

    /// <summary>
    /// Writes lifecycle text logs without letting logger failures escape to Discord command handling.
    /// </summary>
    private void TryWriteLifecycleTextLog(string commandName, string callerDisplay)
    {
        ServerLifecycleAuxiliarySupport.TryRun(
            () => Logger.WriteLog(string.Format("[PZServerCommand - {0}] Caller: {1}", commandName, callerDisplay)),
            "lifecycle audit logging");
    }

    /// <summary>
    /// Presents a verified lifecycle result to Discord without anticipating success.
    /// </summary>
    private Task PresentLifecycleResultAsync(ServerLifecycleResult result, string operation, string logContext)
    {
        return lifecyclePresenter.PresentAsync(
            result,
            operation,
            () => Context.Message.AddReactionAsync(EmojiList.GreenCheck),
            () => Context.Message.AddReactionAsync(EmojiList.RedCross),
            message => Context.Channel.SendMessageAsync(message),
            logContext);
    }

    [Command("perk_info")]
    [Summary("Displays the perk information of player. (!perk_info \"<username>\")")]
    public async Task PerkInfo(string username)
    {
        Logger.WriteLog(string.Format("[BotCommands - perk_info] Caller: {0}, Params: {1}", Context.User.ToString(), username));
        
        var userPerkDataList = ServerLogParsers.PerkLog.Get();

        if(userPerkDataList == null
        || !userPerkDataList.ContainsKey(username))
        {
            await Context.Message.AddReactionAsync(EmojiList.RedCross);
            await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_perk_info_no_result").KeyFormat(("username", username)));
        }
        else
        {
            await Context.Message.AddReactionAsync(EmojiList.GreenCheck);

            List<KeyValuePair<string, string>> perkList = new List<KeyValuePair<string, string>>();

            var userPerkData = userPerkDataList[username];

            foreach(KeyValuePair<string, int> perk in userPerkData.Perks)
                perkList.Add(new KeyValuePair<string, string>(perk.Key, perk.Value.ToString()));

            await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_perk_info_result_title").KeyFormat(("username", username)));
            await DiscordUtility.SendEmbeddedMessage(Context.Message.Channel, perkList);
        }

        var lastCacheTime = ServerLogParsers.PerkLog.LastCacheTime;

        if(lastCacheTime != null)
        {
            await Context.Channel.SendMessageAsync(
                Localization.Get("gen_last_cache_text").KeyFormat(("relative_time", BotUtility.GetPastRelativeTimeStr(DateTime.Now, (DateTime)lastCacheTime)))
            );
        }
    }

    [Command("add_user")]
    [Summary("Adds a new user to the whitelist. (!add_user \"<username>\" \"<password>\")")]
    public async Task AddUser(string username, string password)
    {
        using (CreateCorrelationScope("add_user"))
        {
            await addUserCommandFlow.ExecuteAsync(
                Context.User.ToString(),
                username,
                password,
                () => Context.Message.AddReactionAsync(EmojiList.GreenCheck),
                () => Context.Message.AddReactionAsync(EmojiList.RedCross),
                () => Context.Message.DeleteAsync(),
                NotifyAddUserOperationFailureAsync);
        }
    }

    /// <summary>
    /// Sends a safe Discord notice when add-user fails without exposing sensitive command data.
    /// </summary>
    private async Task NotifyAddUserOperationFailureAsync()
    {
        if (!ServerUtility.IsServerRunning())
            await Context.Channel.SendMessageAsync(Localization.Get("warn_server_not_running"));
    }

    [Command("add_user_to_whitelist")]
    [Summary("Adds a single user connected with a password to the whitelist. (!add_user_to_whitelist \"<username>\")")]
    public async Task AddUserToWhiteList(string username)
    {
        await PresentPzCommandAsync("add_user_to_whitelist", () => ServerUtility.Commands.AddUserToWhiteList(username));
    }

    [Command("remove_user_from_white_list")]
    [Summary("Removes a single user connected with a password to the whitelist. (!remove_user_from_whitelist \"<username>\")")]
    public async Task RemoveUserFromWhiteList(string username)
    {
        await PresentPzCommandAsync("remove_user_from_whitelist", () => ServerUtility.Commands.RemoveUserFromWhiteList(username));
    }

    [Command("ban_steamid")]
    [Summary("Bans a Steam ID. (!ban_steamid <steam id>)")]
    public async Task BanId(ulong id)
    {
        await PresentPzCommandAsync("ban_steamid", () => ServerUtility.Commands.BanId(id));
    }

    [Command("unban_steamid")]
    [Summary("Unbans a Steam ID. (!unban_steamid <steam id>)")]
    public async Task UnbanId(ulong id)
    {
        await PresentPzCommandAsync("unban_steamid", () => ServerUtility.Commands.UnbanId(id));
    }

    [Command("ban_user")]
    [Summary("Bans a user. (!ban_user \"<username>\")")]
    public async Task BanUser(string username)
    {
        await PresentPzCommandAsync("ban_user", () => ServerUtility.Commands.BanUser(username));
    }

    [Command("unban_user")]
    [Summary("Unbans a user. (!unbanuser \"<username>\")")]
    public async Task UnbanUser(string username)
    {
        await PresentPzCommandAsync("unban_user", () => ServerUtility.Commands.UnbanUser(username));
    }

    [Command("make_admin")]
    [Summary("Gives admin rights to a user. (!make_admin \"<username>\")")]
    public async Task GrantAdmin(string username)
    {
        await PresentPzCommandAsync("make_admin", () => ServerUtility.Commands.GrantAdmin(username));
    }

    [Command("remove_admin")]
    [Summary("Removes admin rights to a user. (!remove_admin \"<username>\")")]
    public async Task RemoveAdmin(string username)
    {
        await PresentPzCommandAsync("remove_admin", () => ServerUtility.Commands.RemoveAdmin(username));
    }

    [Command("kick_user")]
    [Summary("Kicks a user from the server. (!kick_user \"<username>\")")]
    public async Task KickUser(string username)
    {
        await PresentPzCommandAsync("kick_user", () => ServerUtility.Commands.KickUser(username));
    }

    [Command("start_rain")]
    [Summary("Starts rain on the server. (!startrain)")]
    public async Task StartRain()
    {
        await PresentPzCommandAsync("start_rain", () => ServerUtility.Commands.StartRain());
    }

    [Command("stop_rain")]
    [Summary("Stops rain on the server. (!stoprain)")]
    public async Task StopRain()
    {
        await PresentPzCommandAsync("stop_rain", () => ServerUtility.Commands.StopRain());
    }

    [Command("teleport")]
    [Summary("Teleports a player. (!teleport \"<username1>\" \"<username2>\") | Username 1 will be teleported to Username 2.")]
    public async Task Teleport(string username1, string username2)
    {
        await PresentPzCommandAsync("teleport", () => ServerUtility.Commands.Teleport(username1, username2));
    }

    [Command("add_item")]
    [Summary("Gives an item to the player. (!add_item \"<username>\" \"<module.item>\")")]
    public async Task AddItem(string username, string item)
    {
        await PresentPzCommandAsync("add_item", () => ServerUtility.Commands.AddItem(username, item), knownSecrets: PzCommandSensitiveData.CollectKnownSecrets(item));
    }

    [Command("add_xp")]
    [Summary("Gives XP to a player. (!addxp \"<username>\" \"<perk>\" <xp>)")]
    public async Task AddXP(string username, string perk, uint xp)
    {
        await PresentPzCommandAsync("add_xp", () => ServerUtility.Commands.AddXP(username, perk, xp));
    }

    [Command("chopper")]
    [Summary("Places a helicopter event on a random player. (!chopper)")]
    public async Task Chopper()
    {
        await PresentPzCommandAsync("chopper", () => ServerUtility.Commands.Chopper());
    }

    [Command("godmode")]
    [Summary("Makes a player invincible. (!godmode \"<username>\")")]
    public async Task GodMode(string username)
    {
        await PresentPzCommandAsync("godmode", () => ServerUtility.Commands.GodMode(username));
    }

    [Command("invisible")]
    [Summary("Makes a player invisible to zombies. (!invisible \"<username>\")")]
    public async Task Invisible(string username)
    {
        await PresentPzCommandAsync("invisible", () => ServerUtility.Commands.Invisible(username));
    }

    [Command("noclip")]
    [Summary("Allows a player to pass through solid objects. (!noclip \"<username>\")")]
    public async Task NoClip(string username)
    {
        await PresentPzCommandAsync("noclip", () => ServerUtility.Commands.NoClip(username));
    }

    [Command("show_options")]
    [Summary("Shows a list of current server options and values. (Prints to the server console) (!show_options)")]
    public async Task ShowOptions()
    {
        await PresentPzCommandAsync("show_options", () => ServerUtility.Commands.ShowOptions());
    }

    [Command("reload_options")]
    [Summary("Reloads server options. (!reload_options)")]
    public async Task ReloadOptions()
    {
        await PresentPzCommandAsync("reload_options", () => ServerUtility.Commands.ReloadOptions());
    }

    [Command("change_option")]
    [Summary("Changes a server option. (!change_option \"<option>\" \"<newOption>\")")]
    public async Task ChangeOption(string option, string newOption)
    {
        await PresentPzCommandAsync(
            "change_option",
            () => ServerUtility.Commands.ChangeOption(option, newOption),
            knownSecrets: PzCommandSensitiveData.CollectKnownSecrets(option, newOption));
    }

    [Command("workshop_mod")]
    [Summary("Adds or removes a workshop mod from a workshop url. (!workshop_mod <add|remove> <links to workshop mods>)")]
    [Remarks("skip")]
    public async Task WorkshopMod(string type, params string[] workshopModUrls)
    {
        using (CreateCorrelationScope("workshop_mod"))
        {
            if (type.ToLower() != "add" && type.ToLower() != "remove")
            {
                await Context.Message.AddReactionAsync(EmojiList.RedCross);
                await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_workshop_mod_change_type"));
                return;
            }

            string configFilePath = ServerUtility.GetServerConfigIniFilePath();
            if (string.IsNullOrEmpty(configFilePath))
            {
                await Context.Message.AddReactionAsync(EmojiList.RedCross);
                await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_workshop_mod_config_err"));
                return;
            }

            IniParser.IniData iniData = IniParser.Parse(configFilePath);
            if (iniData == null)
            {
                await Context.Message.AddReactionAsync(EmojiList.RedCross);
                await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_workshop_mod_ini_err"));
                return;
            }

            List<string> workshopIdList = new List<string>(iniData.GetValue("WorkshopItems").Split(';'));
            List<string> modIdList = new List<string>(iniData.GetValue("Mods").Split(';'));
            List<string> workshopModIdList = new List<string>();
            string pattern = @"id=\d*";
            Regex rg = new Regex(pattern);

            foreach (string workshopModUrl in workshopModUrls)
            {
                MatchCollection matchedId = rg.Matches(workshopModUrl);
                workshopModIdList.Add(matchedId[0].Value.Replace("id=",""));
            }

            string[] workshopModIds = workshopModIdList.ToArray();
            var itemDetails = await SteamWebAPI.GetWorkshopItemDetails(workshopModIds);
            pattern = @"Mod ID: .*(?!Mod ID: )";
            rg = new Regex(pattern);

            foreach (var item in itemDetails)
            {
                if (type.ToLower()=="add") { workshopIdList.Add(item.PublishedFileId); }
                else if (type.ToLower() == "remove") { workshopIdList.Remove(item.PublishedFileId); }
                MatchCollection matchedId = rg.Matches(item.Description);
                foreach (Match match in matchedId)
                {
                    string matchStr = match.Value.Replace("Mod ID: ", "").TrimEnd(new char[] { '\r', '\n' });
                    if (type.ToLower() == "add") { modIdList.Add(matchStr); }
                    else if (type.ToLower() == "remove") { modIdList.Remove(matchStr); }
                }
            }

            PzServerCommandResult modsResult = ServerUtility.Commands.ChangeOption("Mods", string.Join(";", modIdList.Distinct()).TrimStart(';'));
            if (!modsResult.IsSuccess)
            {
                await pzServerCommandPresenter.PresentAsync(
                    modsResult,
                    "workshop_mod.change_option.mods",
                    Context.User.ToString(),
                    Context.Guild?.Id,
                    Context.Channel?.Id,
                    () => Task.CompletedTask,
                    () => Context.Message.AddReactionAsync(EmojiList.RedCross),
                    message => Context.Channel.SendMessageAsync(message));
                return;
            }

            PzServerCommandResult workshopResult = ServerUtility.Commands.ChangeOption(
                "WorkshopItems",
                string.Join(";", workshopIdList.Distinct()).TrimStart(';'));
            if (!workshopResult.IsSuccess)
            {
                await pzServerCommandPresenter.PresentAsync(
                    workshopResult,
                    "workshop_mod.change_option.workshop_items",
                    Context.User.ToString(),
                    Context.Guild?.Id,
                    Context.Channel?.Id,
                    () => Task.CompletedTask,
                    () => Context.Message.AddReactionAsync(EmojiList.RedCross),
                    message => Context.Channel.SendMessageAsync(message));
                return;
            }

            Logger.WriteLog(string.Format("[PZServerCommand - add_workshop_mod] Caller: {0}, Params: {1}", Context.User.ToString(), string.Join(", ", workshopModUrls)));

            if (type.ToLower()=="add")
                await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_workshop_mod_add_ok"));
            else if (type.ToLower() == "remove")
                await Context.Channel.SendMessageAsync(Localization.Get("disc_cmd_workshop_mod_remove_ok"));

            await Context.Message.AddReactionAsync(EmojiList.GreenCheck);
        }
    }

    [Command("add_workshop_mod")]
    [Summary("Adds a workshop mod from the workshop mod url. (!add_workshop_mod <workshop mod urls with spaces in-between>)")]
    public async Task AddWorkshopMod(params string[] workshopModUrls)
    {
        await WorkshopMod("add", workshopModUrls);
    }

    [Command("remove_workshop_mod")]
    [Summary("Removes a workshop mod from the workshop mod url. (!remove_workshop_mod <workshop mod urls with spaces in-between>)")]
    public async Task RemoveWorkshopMod(params string[] workshopModUrls)
    {
        await WorkshopMod("remove", workshopModUrls);
    }

    /// <summary>
    /// Presents a typed PZ command result with correlation and honest Discord feedback.
    /// </summary>
    private async Task PresentPzCommandAsync(
        string operation,
        Func<PzServerCommandResult> execute,
        int? freeTextLength = null,
        string[] knownSecrets = null)
    {
        using (CreateCorrelationScope(operation))
        {
            PzServerCommandResult result = PzServerCommandExecutor.ExecuteSafely(execute);

            await pzServerCommandPresenter.PresentAsync(
                result,
                operation,
                Context.User.ToString(),
                Context.Guild?.Id,
                Context.Channel?.Id,
                () => Context.Message.AddReactionAsync(EmojiList.GreenCheck),
                () => Context.Message.AddReactionAsync(EmojiList.RedCross),
                message => Context.Channel.SendMessageAsync(message),
                freeTextLength: freeTextLength,
                knownSecrets: knownSecrets);
        }
    }

    /// <summary>
    /// Creates a Discord command correlation scope for the current handler.
    /// </summary>
    private IDisposable CreateCorrelationScope(string operation)
    {
        return OperationCorrelationContext.BeginScope(
            "discord_command",
            operation,
            Context.User.ToString(),
            Context.Guild?.Id,
            Context.Channel?.Id);
    }
}
