using Discord.Commands;
using Discord.WebSocket;
using System;
using System.Threading.Tasks;

public static class Application
{
    public const string BotDisplayName = "SOW Gatekeeper 26";
    public const string BotRepoURL = "https://github.com/erneare85/PZServerDiscordBot";
    public static readonly SemanticVersion BotVersion = new SemanticVersion(1, 0, 0, DevelopmentStage.Release);
    public static Settings.BotSettings     BotSettings;

    public static DiscordSocketClient  Client;
    public static CommandService       Commands;
    public static IServiceProvider     Services;
    public static CommandHandler       CommandHandler;
    public static DateTime             StartTime = DateTime.UtcNow;
}
