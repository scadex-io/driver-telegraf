using Microsoft.Extensions.Logging;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// Where a connection is, as the status says it. An agent pushes: nothing opens a link, so the connection is as live as its data is.
/// It records what has been seen and decides nothing but the words: <see cref="AgentStates.Of"/> is the one place that says which.
/// </summary>
internal enum AgentState
{
    /// <summary>Nothing has arrived yet, and the stale limit hasn't passed since the connection started.</summary>
    Waiting,
    /// <summary>Data arrived, and the stale limit has not passed since the last of it.</summary>
    Receiving,
    /// <summary>Nothing has arrived for the stale limit. The tags read bad, keeping their last values.</summary>
    Stale,
    /// <summary>The connection has been shut down.</summary>
    Stopped,
}

internal static class AgentStates
{
    /// <summary>The words the status shows. They are part of the contract.</summary>
    public static string Wire(this AgentState state) => state switch
    {
        AgentState.Waiting => "waiting",
        AgentState.Receiving => "receiving",
        AgentState.Stale => "stale",
        AgentState.Stopped => "stopped",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// The state of a connection that was started at <paramref name="startedAt"/> and last had data at <paramref name="lastReceived"/>
    /// (null for never). A limit of 0 never goes stale. The time is counted from the start when there has been no data, so an agent
    /// that never comes is noticed too.
    /// </summary>
    public static AgentState Of(DateTimeOffset startedAt, DateTimeOffset? lastReceived, int staleAfterSeconds, DateTimeOffset now)
    {
        var since = lastReceived ?? startedAt;
        if (staleAfterSeconds > 0 && now - since >= TimeSpan.FromSeconds(staleAfterSeconds)) return AgentState.Stale;
        return lastReceived is null ? AgentState.Waiting : AgentState.Receiving;
    }

    /// <summary>Stopped is the end. Waiting goes on to receive or to go stale, receiving can go stale, and stale recovers with data.</summary>
    public static bool CanMove(AgentState from, AgentState to) => (from, to) switch
    {
        (AgentState.Stopped, _) => false,
        (_, AgentState.Stopped) => true,
        (AgentState.Waiting, AgentState.Receiving or AgentState.Stale) => true,
        (AgentState.Receiving, AgentState.Stale) => true,
        // Stale goes back to waiting when the limit is switched off and nothing ever came.
        (AgentState.Stale, AgentState.Receiving or AgentState.Waiting) => true,
        _ => false,
    };

    /// <summary>Warning for going stale, information for the first data and for recovering, debug for the rest.</summary>
    public static LogLevel LevelOf(AgentState from, AgentState to) =>
        to == AgentState.Stale ? LogLevel.Warning
        : to is AgentState.Receiving or AgentState.Stopped ? LogLevel.Information
        : LogLevel.Debug;
}
