using System;
using System.Threading;

/// <summary>
/// Async-local operation correlation scope for structured observability.
/// </summary>
public static class OperationCorrelationContext
{
    private static readonly AsyncLocal<ScopeFrame> currentFrame = new AsyncLocal<ScopeFrame>();

    /// <summary>
    /// Current active correlation scope, skipping disposed scopes.
    /// </summary>
    public static OperationCorrelationScope Current
    {
        get
        {
            ScopeFrame frame = currentFrame.Value;
            while (frame != null)
            {
                if (frame.Scope.IsActive)
                    return frame.Scope;

                frame = frame.Parent;
            }

            return null;
        }
    }

    /// <summary>
    /// Begins a nested correlation scope restored on dispose.
    /// </summary>
    public static IDisposable BeginScope(
        string source,
        string operation,
        string actor = null,
        ulong? guildId = null,
        ulong? channelId = null,
        string correlationId = null)
    {
        OperationCorrelationScope scope = new OperationCorrelationScope(
            correlationId ?? CreateCorrelationId(),
            source,
            operation,
            actor,
            guildId,
            channelId);
        ScopeFrame frame = new ScopeFrame(scope, currentFrame.Value);
        scope.AttachFrame(frame);
        currentFrame.Value = frame;
        return scope;
    }

    /// <summary>
    /// Generates an opaque correlation identifier.
    /// </summary>
    public static string CreateCorrelationId()
    {
        return Guid.NewGuid().ToString("N");
    }

    internal static void DetachScopeFrame(ScopeFrame frame)
    {
        if (currentFrame.Value == frame)
            currentFrame.Value = frame.Parent;
    }

    internal sealed class ScopeFrame
    {
        public ScopeFrame(OperationCorrelationScope scope, ScopeFrame parent)
        {
            Scope = scope;
            Parent = parent;
        }

        public OperationCorrelationScope Scope { get; }

        public ScopeFrame Parent { get; }
    }
}

/// <summary>
/// One correlated operation scope with immutable metadata.
/// </summary>
public sealed class OperationCorrelationScope : IDisposable
{
    private OperationCorrelationContext.ScopeFrame frame;
    private int disposed;

    internal OperationCorrelationScope(
        string correlationId,
        string source,
        string operation,
        string actor,
        ulong? guildId,
        ulong? channelId)
    {
        CorrelationId = correlationId;
        Source = source;
        Operation = operation;
        Actor = actor;
        GuildId = guildId;
        ChannelId = channelId;
    }

    public string CorrelationId { get; }

    public string Source { get; }

    public string Operation { get; }

    public string Actor { get; }

    public ulong? GuildId { get; }

    public ulong? ChannelId { get; }

    public bool IsActive => disposed == 0;

    internal void AttachFrame(OperationCorrelationContext.ScopeFrame attachedFrame)
    {
        frame = attachedFrame;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (frame != null)
            OperationCorrelationContext.DetachScopeFrame(frame);
    }
}
