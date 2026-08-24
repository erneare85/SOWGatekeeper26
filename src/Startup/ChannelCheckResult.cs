using System.Collections.Generic;

/// <summary>
/// Outcome of validating configured Discord channels after Ready.
/// </summary>
public enum ChannelCheckOutcome
{
    Complete,
    SetupRequired,
    NoGuild,
    NoChannels
}

/// <summary>
/// Typed result of the post-Ready channel validation pass.
/// </summary>
public sealed class ChannelCheckResult
{
    public ChannelCheckResult(
        ChannelCheckOutcome outcome,
        IReadOnlyList<string> issues = null,
        IReadOnlyList<string> warnings = null)
    {
        Outcome = outcome;
        Issues = issues ?? new string[0];
        Warnings = warnings ?? new string[0];
    }

    public ChannelCheckOutcome Outcome { get; }

    public IReadOnlyList<string> Issues { get; }

    /// <summary>Best-effort auxiliary warnings that did not change the primary outcome.</summary>
    public IReadOnlyList<string> Warnings { get; }

    public bool IsOperational => Outcome == ChannelCheckOutcome.Complete;

    public bool RequiresFatalExit => Outcome == ChannelCheckOutcome.NoGuild || Outcome == ChannelCheckOutcome.NoChannels;
}
