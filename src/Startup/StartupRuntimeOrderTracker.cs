using System.Collections.Generic;

/// <summary>
/// Records startup runtime steps for deterministic tests.
/// </summary>
public sealed class StartupRuntimeOrderTracker
{
    public IList<string> Steps { get; } = new List<string>();

    /// <summary>
    /// Records a named startup step when a tracker is present.
    /// </summary>
    public void Record(string step)
    {
        if (!string.IsNullOrEmpty(step))
            Steps.Add(step);
    }
}
