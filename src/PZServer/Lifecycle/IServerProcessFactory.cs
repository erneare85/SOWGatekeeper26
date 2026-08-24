/// <summary>
/// Creates new PZ server process instances for the lifecycle coordinator.
/// </summary>
public interface IServerProcessFactory
{
    /// <summary>
    /// Starts a new server process from the configured batch file path.
    /// </summary>
    IServerProcessHandle Start(string serverBatchPath);
}
