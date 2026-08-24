using System.Threading.Tasks;

/// <summary>
/// Application startup entry invoked from the configured startup object.
/// </summary>
public static class StartupEntry
{
    private static int Main(string[] _) => RunAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Runs validated startup and returns the process exit code.
    /// </summary>
    public static async Task<int> RunAsync()
    {
#if EXPORT_DEFAULT_LOCALIZATION
        Application.BotSettings = new Settings.BotSettings();
        Localization.LoadValidatedSelection();
        Localization.ExportDefault();
        return (int)StartupExitCode.Success;
#endif
        ApplicationStartupRunner runner = ApplicationStartupRunner.CreateDefault();
        return await runner.RunAsync(new StartupPreflightOptions());
    }
}
