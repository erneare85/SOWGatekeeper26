using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Executes the awaitable backup_server command flow with auxiliary progress reporting.
/// </summary>
public sealed class ServerBackupCommandFlow
{
    private readonly ServerBackupCoordinator coordinator;
    private readonly ServerBackupDiscordPresenter presenter;

    /// <summary>
    /// Creates the production command flow wired to the shared backup coordinator.
    /// </summary>
    public ServerBackupCommandFlow()
        : this(ServerBackupCreator.Coordinator, new ServerBackupDiscordPresenter())
    {
    }

    /// <summary>
    /// Creates a command flow with injectable collaborators for tests.
    /// </summary>
    public ServerBackupCommandFlow(
        ServerBackupCoordinator coordinator,
        ServerBackupDiscordPresenter presenter)
    {
        this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        this.presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
    }

    /// <summary>
    /// Runs one backup command end-to-end and presents the verified result to Discord.
    /// </summary>
    public async Task<ServerBackupResult> ExecuteAsync(
        ServerBackupCommandContext context,
        CancellationToken cancellationToken = default)
    {
        if (context == null)
            throw new ArgumentNullException(nameof(context));

        ServerBackupResult result = await coordinator.CreateSnapshotAsync(
            cancellationToken,
            onAdmittedAsync: () => ServerLifecycleAuxiliarySupport.TryRunAsync(
                context.SendProgressStartAsync,
                "[BotCommands - backup_server] Progress start notification failed.",
                context.LogAuxiliaryFailure));

        if (result.IsSuccess)
        {
            await ServerLifecycleAuxiliarySupport.TryRunAsync(
                () => context.SendProgressFinishAsync(result),
                "[BotCommands - backup_server] Progress finish notification failed.",
                context.LogAuxiliaryFailure);
        }

        await presenter.PresentAsync(
            result,
            context.AddSuccessReactionAsync,
            context.AddFailureReactionAsync,
            context.SendChannelMessageAsync,
            context.ActorLabel,
            context.GuildId,
            context.ChannelId);

        if (result.IsSuccess)
        {
            ServerLifecycleAuxiliarySupport.TryRun(
                () => context.WriteSuccessLog(result),
                "backup success logging");
        }

        return result;
    }
}

/// <summary>
/// Injectable collaborators for the backup_server Discord command flow.
/// </summary>
public sealed class ServerBackupCommandContext
{
    public Func<Task> SendProgressStartAsync { get; set; }

    public Func<ServerBackupResult, Task> SendProgressFinishAsync { get; set; }

    public Func<Task> AddSuccessReactionAsync { get; set; }

    public Func<Task> AddFailureReactionAsync { get; set; }

    public Func<string, Task> SendChannelMessageAsync { get; set; }

    public Action<ServerBackupResult> WriteSuccessLog { get; set; }

    public Action<string> LogAuxiliaryFailure { get; set; }

    public string ActorLabel { get; set; }

    public ulong? GuildId { get; set; }

    public ulong? ChannelId { get; set; }
}
