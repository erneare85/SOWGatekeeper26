using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Single authority for PZ server start, save, stop and restart with mutual exclusion.
/// </summary>
public sealed class ServerLifecycleCoordinator
{
    private const string ServerBatchPath = ".\\server.bat";

    private readonly SemaphoreSlim operationLock = new SemaphoreSlim(1, 1);
    private readonly IServerProcessFactory processFactory;
    private readonly IProcessDelay processDelay;
    private readonly Func<bool> isBackupRunning;
    private readonly ServerBackupLifecycleGate backupLifecycleGate;
    private readonly Action onStartConfirmed;
    private readonly Action<IServerProcessHandle> registerProcess;
    private readonly Action clearRegisteredProcess;

    private IServerProcessHandle trackedProcess;

    /// <summary>
    /// Creates the production coordinator wired to <see cref="ServerUtility"/>.
    /// </summary>
    public ServerLifecycleCoordinator()
        : this(
            new SystemServerProcessFactory(),
            new SystemProcessDelay(),
            () => ServerBackupCreator.IsExclusiveOperationRunning,
            ServerUtility.ResetServerRestartInterval,
            RegisterProductionProcess,
            ClearProductionProcess,
            ServerBackupLifecycleGate.Production)
    {
    }

    /// <summary>
    /// Creates a coordinator with injectable collaborators for tests.
    /// </summary>
    public ServerLifecycleCoordinator(
        IServerProcessFactory processFactory,
        IProcessDelay processDelay,
        Func<bool> isBackupRunning,
        Action onStartConfirmed,
        Action<IServerProcessHandle> registerProcess,
        Action clearRegisteredProcess,
        ServerBackupLifecycleGate backupLifecycleGate = null)
    {
        this.processFactory = processFactory ?? throw new ArgumentNullException(nameof(processFactory));
        this.processDelay = processDelay ?? throw new ArgumentNullException(nameof(processDelay));
        this.isBackupRunning = isBackupRunning ?? throw new ArgumentNullException(nameof(isBackupRunning));
        this.backupLifecycleGate = backupLifecycleGate ?? ServerBackupLifecycleGate.Production;
        this.onStartConfirmed = onStartConfirmed ?? delegate { };
        this.registerProcess = registerProcess ?? throw new ArgumentNullException(nameof(registerProcess));
        this.clearRegisteredProcess = clearRegisteredProcess ?? throw new ArgumentNullException(nameof(clearRegisteredProcess));
    }

    /// <summary>
    /// Returns whether the coordinator currently tracks a live process instance.
    /// </summary>
    public bool IsServerRunning()
    {
        return trackedProcess != null && !trackedProcess.HasExited;
    }

    /// <summary>
    /// Confirms the save command was written and flushed. Does not wait for in-game persistence ACK.
    /// </summary>
    public async Task<ServerLifecycleResult> SaveAsync(CancellationToken cancellationToken = default)
    {
        (bool acquired, ServerLifecycleResult cancelledResult) = await TryAcquireLockAsync(cancellationToken);
        if (!acquired)
            return cancelledResult;

        try
        {
            if (!IsServerRunning())
                return new ServerLifecycleResult(ServerLifecycleOutcome.AlreadyStopped);

            return WriteCommand(trackedProcess, "save");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled);
        }
        catch (Exception ex)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.UnexpectedFailure, ex);
        }
        finally
        {
            operationLock.Release();
        }
    }

    /// <summary>
    /// Starts the server when allowed and confirms the process remains alive for the configured window.
    /// </summary>
    public async Task<ServerLifecycleResult> StartAsync(CancellationToken cancellationToken = default)
    {
        bool invokeOnStartConfirmed = false;
        ServerLifecycleResult result;

        (bool acquired, ServerLifecycleResult cancelledResult) = await TryAcquireLockAsync(cancellationToken);
        if (!acquired)
            return cancelledResult;

        try
        {
            (result, invokeOnStartConfirmed) = await StartWhileLockedAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled);
            invokeOnStartConfirmed = false;
        }
        catch (Exception ex)
        {
            result = new ServerLifecycleResult(ServerLifecycleOutcome.UnexpectedFailure, ex);
            invokeOnStartConfirmed = false;
        }
        finally
        {
            operationLock.Release();
        }

        if (invokeOnStartConfirmed)
            ServerLifecycleAuxiliarySupport.TryRun(onStartConfirmed, "onStartConfirmed");

        return result;
    }

    /// <summary>
    /// Saves, sends quit and waits for the captured instance to exit within the configured timeout.
    /// </summary>
    public async Task<ServerLifecycleResult> StopAsync(CancellationToken cancellationToken = default)
    {
        (bool acquired, ServerLifecycleResult cancelledResult) = await TryAcquireLockAsync(cancellationToken);
        if (!acquired)
            return cancelledResult;

        try
        {
            if (!IsServerRunning())
                return new ServerLifecycleResult(ServerLifecycleOutcome.AlreadyStopped);

            IServerProcessHandle capturedProcess = trackedProcess;
            ServerLifecycleSettings settings = GetNormalizedSettings();

            ServerLifecycleResult saveResult = WriteCommand(capturedProcess, "save");
            if (!saveResult.IsSuccess)
                return saveResult;

            ServerLifecycleResult quitResult = WriteCommand(capturedProcess, "quit");
            if (!quitResult.IsSuccess)
                return quitResult;

            return await AwaitCapturedExitOrEscalateAsync(capturedProcess, settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled);
        }
        catch (Exception ex)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.UnexpectedFailure, ex);
        }
        finally
        {
            operationLock.Release();
        }
    }

    /// <summary>
    /// Stops the captured running instance and starts a replacement only after confirmed exit.
    /// </summary>
    public async Task<ServerLifecycleResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        bool invokeOnStartConfirmed = false;
        ServerLifecycleResult result;

        (bool acquired, ServerLifecycleResult cancelledResult) = await TryAcquireLockAsync(cancellationToken);
        if (!acquired)
            return cancelledResult;

        try
        {
            if (!IsServerRunning())
            {
                result = new ServerLifecycleResult(ServerLifecycleOutcome.AlreadyStopped);
            }
            else
            {
                ServerLifecycleResult stopResult = await StopCapturedInstanceAsync(cancellationToken);
                if (!stopResult.IsSuccess && stopResult.Outcome != ServerLifecycleOutcome.AlreadyStopped)
                {
                    result = stopResult;
                }
                else if (IsServerRunning())
                {
                    result = new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout);
                }
                else
                {
                    ServerLifecycleStopPhase previousStopPhase = ResolveStopPhase(stopResult);
                    (ServerLifecycleResult startResult, bool startConfirmed) = await StartWhileLockedAsync(cancellationToken);
                    invokeOnStartConfirmed = startConfirmed;

                    if (!startResult.IsSuccess)
                    {
                        result = ServerLifecycleResult.FailedReplacementAfterStop(
                            startResult.Outcome,
                            previousStopPhase,
                            startResult.TechnicalException);
                    }
                    else if (previousStopPhase == ServerLifecycleStopPhase.ForceKill)
                    {
                        result = ServerLifecycleResult.RestartAfterForceKill();
                    }
                    else
                    {
                        result = new ServerLifecycleResult(
                            ServerLifecycleOutcome.Succeeded,
                            restartMetadata: ServerLifecycleRestartMetadata.ForCompletedRestart(previousStopPhase));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled);
            invokeOnStartConfirmed = false;
        }
        catch (Exception ex)
        {
            result = new ServerLifecycleResult(ServerLifecycleOutcome.UnexpectedFailure, ex);
            invokeOnStartConfirmed = false;
        }
        finally
        {
            operationLock.Release();
        }

        if (invokeOnStartConfirmed)
            ServerLifecycleAuxiliarySupport.TryRun(onStartConfirmed, "onStartConfirmed");

        return result;
    }

    /// <summary>
    /// Acquires the lifecycle lock or returns a cancelled result without releasing an unowned lock.
    /// </summary>
    private async Task<(bool acquired, ServerLifecycleResult cancelledResult)> TryAcquireLockAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await operationLock.WaitAsync(cancellationToken);
            return (true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (false, new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled));
        }
    }

    /// <summary>
    /// Stops the captured instance while the lifecycle lock is already held.
    /// </summary>
    private async Task<ServerLifecycleResult> StopCapturedInstanceAsync(CancellationToken cancellationToken)
    {
        IServerProcessHandle capturedProcess = trackedProcess;
        if (capturedProcess == null || capturedProcess.HasExited)
            return new ServerLifecycleResult(ServerLifecycleOutcome.AlreadyStopped);

        ServerLifecycleSettings settings = GetNormalizedSettings();
        ServerLifecycleResult saveResult = WriteCommand(capturedProcess, "save");
        if (!saveResult.IsSuccess)
            return saveResult;

        ServerLifecycleResult quitResult = WriteCommand(capturedProcess, "quit");
        if (!quitResult.IsSuccess)
            return quitResult;

        return await AwaitCapturedExitOrEscalateAsync(capturedProcess, settings, cancellationToken);
    }

    /// <summary>
    /// Starts a server while the lifecycle lock is already held.
    /// </summary>
    private async Task<(ServerLifecycleResult result, bool invokeOnStartConfirmed)> StartWhileLockedAsync(
        CancellationToken cancellationToken)
    {
        using (backupLifecycleGate.EnterStartAdmission())
        {
            if (isBackupRunning())
                return (new ServerLifecycleResult(ServerLifecycleOutcome.BlockedByBackup), false);

            if (IsServerRunning())
                return (new ServerLifecycleResult(ServerLifecycleOutcome.AlreadyStarted), false);

            ServerLifecycleSettings settings = GetNormalizedSettings();
            IServerProcessHandle startedProcess;

            try
            {
                startedProcess = processFactory.Start(ServerBatchPath);
            }
            catch (Exception ex)
            {
                return (new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed, ex), false);
            }

            if (startedProcess == null)
                return (new ServerLifecycleResult(ServerLifecycleOutcome.StartFailed), false);

            trackedProcess = startedProcess;
            ServerLifecycleAuxiliarySupport.TryRun(registerProcess, startedProcess, "registerProcess");

            await processDelay.DelayAsync(TimeSpan.FromSeconds(settings.StartConfirmationSeconds), cancellationToken);

            if (trackedProcess.HasExited)
            {
                ClearTrackedProcess();
                return (new ServerLifecycleResult(ServerLifecycleOutcome.ProcessExitedDuringConfirmation), false);
            }

            return (ServerLifecycleResult.Success(), true);
        }
    }

    /// <summary>
    /// Waits for graceful exit and optionally escalates to force-kill on the same captured instance.
    /// </summary>
    private async Task<ServerLifecycleResult> AwaitCapturedExitOrEscalateAsync(
        IServerProcessHandle capturedProcess,
        ServerLifecycleSettings settings,
        CancellationToken cancellationToken)
    {
        ServerLifecycleResult exitResult = await AwaitCapturedExitAsync(
            capturedProcess,
            settings.GracefulStopTimeoutSeconds * 1000,
            cancellationToken);

        if (exitResult != null)
            return exitResult;

        if (!settings.EnableForceKillOnStopTimeout)
            return new ServerLifecycleResult(ServerLifecycleOutcome.StopTimeout);

        return await ForceKillCapturedProcessAsync(capturedProcess, cancellationToken);
    }

    /// <summary>
    /// Waits for the captured instance to exit and clears tracking when confirmed.
    /// </summary>
    private async Task<ServerLifecycleResult> AwaitCapturedExitAsync(
        IServerProcessHandle capturedProcess,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ProcessExitWaitResult waitResult;

        try
        {
            waitResult = await capturedProcess.WaitForExitAsync(timeoutMilliseconds, cancellationToken);
        }
        catch (Exception ex)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.UnexpectedFailure, ex);
        }

        if (capturedProcess.HasExited || waitResult == ProcessExitWaitResult.Exited)
        {
            ClearTrackedProcessIfMatches(capturedProcess);
            return ServerLifecycleResult.Success();
        }

        if (waitResult == ProcessExitWaitResult.Cancelled)
            return new ServerLifecycleResult(ServerLifecycleOutcome.OperationCancelled);

        return null;
    }

    /// <summary>
    /// Attempts force-kill on the captured instance without starting a replacement.
    /// </summary>
    private async Task<ServerLifecycleResult> ForceKillCapturedProcessAsync(
        IServerProcessHandle capturedProcess,
        CancellationToken cancellationToken)
    {
        if (capturedProcess.HasExited)
        {
            ClearTrackedProcessIfMatches(capturedProcess);
            return ServerLifecycleResult.Success();
        }

        try
        {
            capturedProcess.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.ForceKillFailed, ex);
        }

        ServerLifecycleResult exitResult = await AwaitCapturedExitAsync(capturedProcess, 5000, cancellationToken);
        if (exitResult != null && exitResult.IsSuccess)
            return new ServerLifecycleResult(ServerLifecycleOutcome.ForceKillSucceeded);

        if (exitResult != null && exitResult.Outcome == ServerLifecycleOutcome.OperationCancelled)
            return exitResult;

        if (exitResult != null && exitResult.TechnicalException != null)
            return new ServerLifecycleResult(ServerLifecycleOutcome.ForceKillFailed, exitResult.TechnicalException);

        return new ServerLifecycleResult(ServerLifecycleOutcome.ForceKillFailed);
    }

    private static ServerLifecycleStopPhase ResolveStopPhase(ServerLifecycleResult stopResult)
    {
        if (stopResult.Outcome == ServerLifecycleOutcome.ForceKillSucceeded)
            return ServerLifecycleStopPhase.ForceKill;

        if (stopResult.IsSuccess)
            return ServerLifecycleStopPhase.Graceful;

        return ServerLifecycleStopPhase.None;
    }

    private static ServerLifecycleResult WriteCommand(IServerProcessHandle process, string command)
    {
        try
        {
            process.WriteLine(command);
            process.Flush();
            return ServerLifecycleResult.Success();
        }
        catch (Exception ex)
        {
            return new ServerLifecycleResult(ServerLifecycleOutcome.StdinCommandFailed, ex);
        }
    }

    private static ServerLifecycleSettings GetNormalizedSettings()
    {
        ServerLifecycleSettings settings = Application.BotSettings?.ServerLifecycleSettings
            ?? new ServerLifecycleSettings();
        settings.Normalize();
        return settings;
    }

    private void ClearTrackedProcessIfMatches(IServerProcessHandle capturedProcess)
    {
        if (trackedProcess == capturedProcess)
            ClearTrackedProcess();
    }

    private void ClearTrackedProcess()
    {
        trackedProcess = null;
        ServerLifecycleAuxiliarySupport.TryRun(clearRegisteredProcess, "clearRegisteredProcess");
    }

    private static void RegisterProductionProcess(IServerProcessHandle handle)
    {
        SystemServerProcessHandle systemHandle = handle as SystemServerProcessHandle;
        ServerUtility.ServerProcess = systemHandle?.Process;
    }

    private static void ClearProductionProcess()
    {
        ServerUtility.ServerProcess = null;
    }
}
