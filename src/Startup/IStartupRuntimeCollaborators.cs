using System;
using System.Threading;
using System.Threading.Tasks;
using Discord.WebSocket;

/// <summary>
/// Injectable startup collaborators used by the production runtime host.
/// </summary>
public interface IStartupCommandSetup
{
    Task SetupAsync();
}

/// <summary>
/// Registers and starts runtime schedules during startup.
/// </summary>
public interface IStartupScheduleBootstrap
{
    void RegisterAndStart();
}

/// <summary>
/// Runs optional initial auto-start after operational startup.
/// </summary>
public interface IStartupAutoStartBootstrap
{
    Task RunIfEnabledAsync();
}

/// <summary>
/// Production command setup wrapper.
/// </summary>
public sealed class ProductionStartupCommandSetup : IStartupCommandSetup
{
    public async Task SetupAsync()
    {
        await Application.CommandHandler.SetupAsync();
        DiscordUtility.OrganizeCommands();
    }
}

/// <summary>
/// Production schedule bootstrap wrapper.
/// </summary>
public sealed class ProductionStartupScheduleBootstrap : IStartupScheduleBootstrap
{
    public void RegisterAndStart()
    {
        StartupScheduleRegistration.RegisterOperationalSchedules();
        Scheduler.Start(1000);
    }
}

/// <summary>
/// Production auto-start wrapper.
/// </summary>
public sealed class ProductionStartupAutoStartBootstrap : IStartupAutoStartBootstrap
{
    public Task RunIfEnabledAsync()
    {
    #if DEBUG
        return Task.CompletedTask;
    #else
        if (Application.BotSettings?.BotFeatureSettings?.AutoServerStart == true)
            return InitialAutoStartSupport.RunIfEnabledAsync(Application.BotSettings.BotFeatureSettings.AutoServerStart);

        return Task.CompletedTask;
    #endif
    }
}
