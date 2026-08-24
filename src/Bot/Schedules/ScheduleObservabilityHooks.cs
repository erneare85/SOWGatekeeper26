using System;
using System.Threading.Tasks;

/// <summary>
/// Internal test hooks for schedule observability wiring without redesigning R-006.
/// </summary>
internal static class ScheduleObservabilityHooks
{
    internal static Func<ServerRestartScheduleContext, Task<ServerLifecycleResult>> ServerRestartExecuteOverride { get; set; }

    internal static Func<AutoServerStartScheduleContext, Task<ServerLifecycleResult>> AutoServerStartExecuteOverride { get; set; }

    /// <summary>
    /// Restores production defaults for schedule hooks.
    /// </summary>
    internal static void Reset()
    {
        ServerRestartExecuteOverride = null;
        AutoServerStartExecuteOverride = null;
    }
}
