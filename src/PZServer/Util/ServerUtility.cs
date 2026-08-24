using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

public static class ServerUtility
{
    private const string serverFile = ".\\server.bat";
    public static Process ServerProcess = null;
    public static bool AbortNextTimedServerRestart = false;
    public static readonly ServerLifecycleCoordinator Lifecycle = new ServerLifecycleCoordinator();

    public static bool CanStartServer()
    {
        return !Lifecycle.IsServerRunning() && !ServerBackupCreator.IsExclusiveOperationRunning;
    }

    public static bool IsServerRunning()
    {
        return Lifecycle.IsServerRunning();
    }
    
    public static string GetServerConfigIniFilePath()
    {
        string[] fileList = Directory.GetFiles(ServerPath.ServerSettingsPath(), "*.ini", SearchOption.TopDirectoryOnly);
        return fileList.Length > 0 ? fileList[0] : null;
    }

    public static string GetServerConfigIniFileName(bool cropExtension = false)
    {
        string filePath = GetServerConfigIniFilePath();
        return string.IsNullOrEmpty(filePath) ? null 
                                              : (cropExtension ? Path.GetFileNameWithoutExtension(filePath) 
                                                               : Path.GetFileName(filePath));
    }

    public static uint InitiateServerRestart(uint intervalMS)
    {
        uint restartInMinutes = intervalMS / (60 * 1000);
        
        // This updated interval will be set back to the value in settings when StartServer() is called.
        Scheduler.GetItem("ServerRestart")?.UpdateInterval(intervalMS);
        ResetServerRestartAnnouncerInterval();
        
        Application.StartTime = DateTime.UtcNow.AddMinutes(restartInMinutes);

        return restartInMinutes;
    }

    public static void ResetServerRestartInterval()
    {
        Scheduler.GetItem("ServerRestart")?.UpdateInterval(Application.BotSettings.ServerScheduleSettings.GetServerRestartSchedule());
        ResetServerRestartAnnouncerInterval();
    }

    public static void ResetServerRestartAnnouncerInterval()
    {
        ScheduleItem serverRestartAnnouncer = Scheduler.GetItem("ServerRestartAnnouncer");
        
        if(serverRestartAnnouncer != null)
        {
            serverRestartAnnouncer.Args = null;
            serverRestartAnnouncer.UpdateInterval();
        }
    }

    public static class Commands
    {
        public static PzServerCommandResult ServerMsg(string message)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(message))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.server_msg",
                string.Format("servermsg \"{0}\"", message));
        }

        public static void AddUser(string username, string password)
        {
            PzServerCommandResult result = PzServerCommandWriter.Current.WriteAddUser(username, password);
            if (result.IsSuccess)
                return;

            if (result.TechnicalException != null)
                throw result.TechnicalException;

            throw new IOException("PZ adduser write failed with outcome " + result.Outcome);
        }

        public static PzServerCommandResult AddUserToWhiteList(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.add_user_to_whitelist",
                string.Format("addusertowhitelist \"{0}\"", username));
        }

        public static PzServerCommandResult RemoveUserFromWhiteList(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.remove_user_from_whitelist",
                string.Format("removeuserfromwhitelist \"{0}\"", username));
        }

        public static PzServerCommandResult BanId(ulong id)
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.ban_steamid",
                string.Format("banid \"{0}\"", id));
        }

        public static PzServerCommandResult UnbanId(ulong id)
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.unban_steamid",
                string.Format("unbanid \"{0}\"", id));
        }

        public static PzServerCommandResult BanUser(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.ban_user",
                string.Format("banuser \"{0}\"", username));
        }

        public static PzServerCommandResult UnbanUser(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.unban_user",
                string.Format("unbanuser \"{0}\"", username));
        }

        public static PzServerCommandResult GrantAdmin(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.make_admin",
                string.Format("grantadmin \"{0}\"", username));
        }

        public static PzServerCommandResult RemoveAdmin(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.remove_admin",
                string.Format("removeadmin \"{0}\"", username));
        }

        public static PzServerCommandResult KickUser(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.kick_user",
                string.Format("kickuser \"{0}\"", username));
        }

        public static PzServerCommandResult StartRain()
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.start_rain", "startrain");
        }

        public static PzServerCommandResult StopRain()
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.stop_rain", "stoprain");
        }

        public static PzServerCommandResult Teleport(string username1, string username2)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username1)
                || !PzCommandInputValidator.IsValidQuotedParameter(username2))
            {
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);
            }

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.teleport",
                string.Format("teleport \"{0}\" \"{1}\"", username1, username2));
        }

        public static PzServerCommandResult AddItem(string username, string item)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username)
                || !PzCommandInputValidator.IsValidQuotedParameter(item))
            {
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);
            }

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.add_item",
                string.Format("additem \"{0}\" \"{1}\"", username, item));
        }

        public static PzServerCommandResult AddXP(string username, string perk, uint xp)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username)
                || !PzCommandInputValidator.IsValidQuotedParameter(perk))
            {
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);
            }

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.add_xp",
                string.Format("addxp \"{0}\" \"{1}={2}\"", username, perk, xp));
        }

        public static PzServerCommandResult Chopper()
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.chopper", "chopper");
        }

        public static PzServerCommandResult GodMode(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.godmode",
                string.Format("godmode \"{0}\"", username));
        }

        public static PzServerCommandResult Invisible(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.invisible",
                string.Format("invisible \"{0}\"", username));
        }

        public static PzServerCommandResult NoClip(string username)
        {
            if (!PzCommandInputValidator.IsValidQuotedParameter(username))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.noclip",
                string.Format("noclip \"{0}\"", username));
        }

        public static PzServerCommandResult ShowOptions()
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.show_options", "showoptions");
        }

        public static PzServerCommandResult ReloadOptions()
        {
            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.reload_options", "reloadoptions");
        }

        public static PzServerCommandResult ChangeOption(string option, string newOption)
        {
            if (!PzCommandInputValidator.IsValidOptionName(option)
                || !PzCommandInputValidator.IsValidQuotedParameter(newOption))
            {
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);
            }

            return PzServerCommandWriter.Current.WriteFormattedCommand(
                "pz.change_option",
                string.Format("changeoption {0} \"{1}\"", option, newOption));
        }

        /// <summary>
        /// Writes a generic server command while rejecting control-character injection.
        /// </summary>
        public static PzServerCommandResult ServerCommand(string commandText)
        {
            if (!PzCommandInputValidator.IsValidServerCommandText(commandText))
                return new PzServerCommandResult(PzServerCommandOutcome.InvalidInput);

            return PzServerCommandWriter.Current.WriteFormattedCommand("pz.server_cmd", commandText);
        }
    }
}
