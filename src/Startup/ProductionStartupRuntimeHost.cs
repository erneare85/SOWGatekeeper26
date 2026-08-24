using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;

/// <summary>
/// Production startup host that wires Discord, schedules and lifecycle side effects.
/// </summary>
public sealed class ProductionStartupRuntimeHost : IStartupRuntimeHost
{
    private static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Optional test hook for post-operational notification failures.
    /// </summary>
    internal static Func<Task> PostOperationalNotificationsHook { get; set; }

    private readonly IStartupDiscordBootstrap discordBootstrap;
    private readonly IDiscordReadyWaiter readyWaiter;
    private readonly IChannelCheckService channelCheckService;
    private readonly IStartupCommandSetup commandSetup;
    private readonly IStartupScheduleBootstrap scheduleBootstrap;
    private readonly IStartupAutoStartBootstrap autoStartBootstrap;
    private readonly StartupRuntimeOrderTracker orderTracker;
    private readonly StartupExitCodeSource exitCodeSource;
    private readonly TimeSpan readyTimeout;

    public ProductionStartupRuntimeHost(
        IStartupDiscordBootstrap discordBootstrap = null,
        IDiscordReadyWaiter readyWaiter = null,
        IChannelCheckService channelCheckService = null,
        IStartupCommandSetup commandSetup = null,
        IStartupScheduleBootstrap scheduleBootstrap = null,
        IStartupAutoStartBootstrap autoStartBootstrap = null,
        StartupRuntimeOrderTracker orderTracker = null,
        StartupExitCodeSource exitCodeSource = null,
        TimeSpan? readyTimeout = null)
    {
        this.discordBootstrap = discordBootstrap ?? new ProductionStartupDiscordBootstrap();
        this.readyWaiter = readyWaiter ?? new ProductionDiscordReadyWaiter();
        this.channelCheckService = channelCheckService ?? new ProductionChannelCheckService();
        this.commandSetup = commandSetup ?? new ProductionStartupCommandSetup();
        this.scheduleBootstrap = scheduleBootstrap ?? new ProductionStartupScheduleBootstrap();
        this.autoStartBootstrap = autoStartBootstrap ?? new ProductionStartupAutoStartBootstrap();
        this.orderTracker = orderTracker;
        this.exitCodeSource = exitCodeSource ?? new StartupExitCodeSource();
        this.readyTimeout = readyTimeout ?? DefaultReadyTimeout;
    }

    public IList<string> Events => orderTracker?.Steps ?? new List<string>();

    /// <summary>
    /// Runs production startup for the validated preflight result.
    /// </summary>
    public async Task<int> RunAsync(StartupPreflightResult preflight, CancellationToken cancellationToken)
    {
        ResetRuntimeState();
        Application.BotSettings = preflight.Settings;
        DiscordUtility.CacheResolvedToken(preflight.ResolvedToken);

        if (!string.IsNullOrEmpty(preflight.ResolvedBasePath))
            ServerPath.ApplyValidatedBasePath(preflight.ResolvedBasePath);

        if (!string.IsNullOrEmpty(preflight.LocalizationDirectory))
            Localization.SetRuntimeLocalizationDirectory(preflight.LocalizationDirectory);

        Localization.LoadValidatedSelection(preflight.ValidatedLocalizationFilePath);
        orderTracker?.Record("localization_loaded");

        string localizationDirectory = string.IsNullOrEmpty(preflight.LocalizationDirectory)
            ? Localization.LocalizationPath
            : preflight.LocalizationDirectory;
        if (!Directory.Exists(localizationDirectory))
            Directory.CreateDirectory(localizationDirectory);

    #if DEBUG
        Console.WriteLine(Localization.Get("warn_debug_mode"));
    #endif

        DiscordSocketClient client = null;
        StartupRuntimeScope scope = null;

        try
        {
            client = BuildDiscordClient();
            orderTracker?.Record("discord_client_built");
            scope = new StartupRuntimeScope(client, readyWaiter, exitCodeSource, orderTracker);

            await commandSetup.SetupAsync();
            orderTracker?.Record("commands_registered");

            scope.RegisterHandlers();
            orderTracker?.Record("ready_handler_registered");

            try
            {
                await discordBootstrap.LoginAsync(client, preflight.ResolvedToken, cancellationToken);
                orderTracker?.Record("discord_login");
                await client.SetGameAsync(Application.BotDisplayName, type: ActivityType.Playing);
                await discordBootstrap.StartAsync(client, cancellationToken);
                orderTracker?.Record("discord_start_requested");
            }
            catch (Exception ex)
            {
                StartupSafeLogger.LogTechnical(ex, "discord.auth_failed", "Discord", "Discord authentication failed");
                return await scope.ExitAsync((int)StartupExitCode.DiscordAuthenticationFailed);
            }

            DiscordReadyWaitResult readyResult = await scope.WaitForReadyAsync(readyTimeout, cancellationToken);
            int? readyExitCode = scope.ResolveExitCode(readyResult);
            if (readyExitCode.HasValue)
                return await scope.ExitAsync(readyExitCode.Value);

            orderTracker?.Record("discord_ready");

            ChannelCheckResult channelCheck = await channelCheckService.CheckChannelsAsync();
            orderTracker?.Record("channel_check_complete");

            if (channelCheck.RequiresFatalExit)
            {
                if (channelCheck.Outcome == ChannelCheckOutcome.NoGuild)
                    Console.Error.WriteLine("Discord is connected but no guild is available for onboarding.");
                else
                    Console.Error.WriteLine("Discord guild has no text channels available for onboarding.");

                return await scope.ExitAsync((int)StartupExitCode.DiscordChannelEnvironmentInvalid);
            }

            bool operational = preflight.State == StartupPreflightState.Valid && channelCheck.IsOperational;
            if (!operational)
            {
                ApplicationStartupFlags.IsSetupMode = true;
                ApplicationStartupFlags.IsOperational = false;
                orderTracker?.Record("setup_mode");
                Console.Error.WriteLine("Complete channel configuration with the existing setup commands, then restart the bot to enable schedules and server automation.");
                return await scope.WaitForShutdownAsync(cancellationToken);
            }

            try
            {
                ApplicationStartupFlags.IsSetupMode = false;
                ApplicationStartupFlags.IsOperational = true;
                orderTracker?.Record("operational_mode");

                scheduleBootstrap.RegisterAndStart();
                orderTracker?.Record("scheduler_started");

                await autoStartBootstrap.RunIfEnabledAsync();
                orderTracker?.Record("auto_start_attempted");

                if (await channelCheckService.TryAnnounceOperationalAvailabilityAsync())
                    orderTracker?.Record("availability_announced");

                try
                {
                    if (PostOperationalNotificationsHook != null)
                        await PostOperationalNotificationsHook();
                    else
                    {
                        await BotUtility.NotifyLatestBotVersion();
                        await Localization.CheckUpdate();
                    }
                }
                catch (Exception ex)
                {
                    StartupSafeLogger.LogTechnical(ex, "startup.post_operational_failed", "Startup", "Post-operational notifications failed");
                }
            }
            catch (Exception ex)
            {
                StartupSafeLogger.LogTechnical(ex, "startup.operational_activation_failed", "Startup", "Operational activation failed");
                return await scope.ExitAsync((int)StartupExitCode.UnexpectedFailure);
            }

            return await scope.WaitForShutdownAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            StartupSafeLogger.LogTechnical(ex, "startup.unexpected", "Startup", "Unexpected startup runtime failure");
            if (scope != null)
                return await scope.ExitAsync((int)StartupExitCode.UnexpectedFailure);

            await CleanupWithoutScopeAsync(client);
            return (int)StartupExitCode.UnexpectedFailure;
        }
    }

    private static void ResetRuntimeState()
    {
        ApplicationStartupFlags.IsOperational = false;
        ApplicationStartupFlags.IsSetupMode = false;
        DiscordUtility.ResetStartupState();

        try
        {
            Application.CommandHandler?.Teardown();
        }
        catch
        {
        }

        try
        {
            Scheduler.Stop();
            Scheduler.Clear();
            Scheduler.Dispose();
        }
        catch
        {
        }
    }

    private static DiscordSocketClient BuildDiscordClient()
    {
        Application.Client = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds
                | GatewayIntents.GuildMessages
                | GatewayIntents.MessageContent
        });
        Application.Commands = new CommandService();
        Application.Services = null;
        Application.CommandHandler = new CommandHandler(Application.Client, Application.Commands, Application.Services);
        return Application.Client;
    }

    private static async Task CleanupWithoutScopeAsync(DiscordSocketClient client)
    {
        ApplicationStartupFlags.IsOperational = false;
        ApplicationStartupFlags.IsSetupMode = false;
        DiscordUtility.ResetStartupState();

        try
        {
            Application.CommandHandler?.Teardown();
        }
        catch
        {
        }

        try
        {
            Scheduler.Stop();
            Scheduler.Clear();
            Scheduler.Dispose();
        }
        catch
        {
        }

        if (client == null)
            return;

        try
        {
            await client.StopAsync();
        }
        catch
        {
        }

        try
        {
            await client.LogoutAsync();
        }
        catch
        {
        }
    }
}
