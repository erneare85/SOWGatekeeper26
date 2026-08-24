using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Orchestrates validated startup and delegates runtime side effects to an injectable host.
/// </summary>
public sealed class ApplicationStartupRunner
{
    private readonly StartupPreflightCoordinator preflightCoordinator;
    private readonly IStartupRuntimeHost runtimeHost;
    private readonly StartupExitCodeSource exitCodeSource;

    public ApplicationStartupRunner(
        StartupPreflightCoordinator preflightCoordinator,
        IStartupRuntimeHost runtimeHost,
        StartupExitCodeSource exitCodeSource)
    {
        this.preflightCoordinator = preflightCoordinator ?? throw new ArgumentNullException(nameof(preflightCoordinator));
        this.runtimeHost = runtimeHost ?? throw new ArgumentNullException(nameof(runtimeHost));
        this.exitCodeSource = exitCodeSource ?? throw new ArgumentNullException(nameof(exitCodeSource));
    }

    /// <summary>
    /// Creates the production startup runner.
    /// </summary>
    public static ApplicationStartupRunner CreateDefault()
    {
        StartupExitCodeSource exitCodeSource = new StartupExitCodeSource();
        StartupPreflightCoordinator coordinator = new StartupPreflightCoordinator(
            new BotSettingsLoader(),
            new BotSettingsValidator(),
            new LocalizationStartupValidator(),
            new TokenStartupValidator(new DiscordTokenSource(DiscordUtility.DiscordBotTokenFile)),
            new ServerBatValidator());

        return new ApplicationStartupRunner(
            coordinator,
            new ProductionStartupRuntimeHost(exitCodeSource: exitCodeSource),
            exitCodeSource);
    }

    /// <summary>
    /// Runs startup and returns the process exit code.
    /// </summary>
    public async Task<int> RunAsync(StartupPreflightOptions options, CancellationToken cancellationToken = default)
    {
        using (OperationCorrelationContext.BeginScope("startup", "application_startup"))
        {
            StartupPreflightResult preflight = preflightCoordinator.Run(options ?? new StartupPreflightOptions());
            if (preflight.State == StartupPreflightState.Fatal)
            {
                StartupReporter.ReportPreflight(preflight);
                OperationAuditLogger.TryLogOperationOutcome(
                    "application_startup",
                    "failed",
                    "startup",
                    preflight.ExitCode?.ToString());
                return (int)preflight.ExitCode.GetValueOrDefault(StartupExitCode.UnexpectedFailure);
            }

            StartupReporter.ReportPreflight(preflight);
            using (CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, exitCodeSource.Token))
            {
                try
                {
                    int exitCode = await runtimeHost.RunAsync(preflight, linkedCts.Token);
                    OperationAuditLogger.TryLogOperationOutcome(
                        "application_startup",
                        exitCode == (int)StartupExitCode.Success ? "succeeded" : "failed",
                        "startup",
                        exitCode == (int)StartupExitCode.Success ? null : exitCode.ToString());
                    return exitCode;
                }
                catch (Exception ex)
                {
                    StartupReporter.ReportUnexpected(ex);
                    OperationAuditLogger.TryLogOperationOutcome(
                        "application_startup",
                        "failed",
                        "startup",
                        StartupExitCode.UnexpectedFailure.ToString());
                    return (int)StartupExitCode.UnexpectedFailure;
                }
            }
        }
    }
}
