using Microsoft.Extensions.Logging;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>The one place that says what an agent connection's status is, from the clock and the last data. No gateway needed.</summary>
public sealed class AgentStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_state_that_does_not_exist_has_no_word()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ((AgentState)42).Wire());
    }

    [Theory]
    // started 0, last data, limit, now, expected
    [InlineData(null, 60, 0, "Waiting")]
    [InlineData(null, 60, 59, "Waiting")]
    [InlineData(null, 60, 60, "Stale")]
    [InlineData(null, 60, 61, "Stale")]
    [InlineData(null, 1, 0, "Waiting")]
    [InlineData(null, 1, 1, "Stale")]
    [InlineData(5, 60, 5, "Receiving")]
    [InlineData(5, 60, 64, "Receiving")]
    [InlineData(5, 60, 65, "Stale")]
    [InlineData(5, 60, 5000, "Stale")]
    [InlineData(5, 0, 5000000, "Receiving")]
    [InlineData(null, 0, 5000000, "Waiting")]
    [InlineData(5, -1, 5000000, "Receiving")]
    [InlineData(null, -30, 5000000, "Waiting")]
    [InlineData(100, 60, 50, "Receiving")]
    [InlineData(100, 60, 0, "Receiving")]
    public void A_limit_is_reached_at_the_second_it_names_and_a_limit_of_nothing_or_less_never_comes(int? receivedAtSecond, int limit, int nowSecond, string expected)
    {
        var received = receivedAtSecond is { } second ? T0.AddSeconds(second) : (DateTimeOffset?)null;

        Assert.Equal(Enum.Parse<AgentState>(expected), AgentStates.Of(T0, received, limit, T0.AddSeconds(nowSecond)));
    }

    [Fact]
    public void The_limit_is_counted_to_the_tick_so_a_tick_short_of_it_is_not_stale()
    {
        var limit = TimeSpan.FromSeconds(60);

        Assert.Equal(AgentState.Receiving, AgentStates.Of(T0, T0, 60, T0 + limit - TimeSpan.FromTicks(1)));
        Assert.Equal(AgentState.Stale, AgentStates.Of(T0, T0, 60, T0 + limit));
        Assert.Equal(AgentState.Waiting, AgentStates.Of(T0, null, 60, T0 + limit - TimeSpan.FromTicks(1)));
        Assert.Equal(AgentState.Stale, AgentStates.Of(T0, null, 60, T0 + limit));
    }

    [Fact]
    public void The_largest_limit_does_not_overflow_and_a_connection_started_at_the_edge_of_time_is_still_read()
    {
        Assert.Equal(AgentState.Receiving, AgentStates.Of(T0, T0, int.MaxValue, T0.AddDays(365)));
        Assert.Equal(AgentState.Waiting, AgentStates.Of(DateTimeOffset.MaxValue, null, 60, DateTimeOffset.MaxValue));
        Assert.Equal(AgentState.Waiting, AgentStates.Of(DateTimeOffset.MinValue, null, 60, DateTimeOffset.MinValue));
    }

    [Fact]
    public void Data_that_arrived_before_the_connection_started_still_counts_as_data()
    {
        Assert.Equal(AgentState.Receiving, AgentStates.Of(T0, T0.AddSeconds(-30), 60, T0));
    }

    private static readonly AgentState[] All = Enum.GetValues<AgentState>();

    [Fact]
    public void Every_move_between_the_four_states_is_decided_and_this_is_the_whole_table()
    {
        var allowed = new HashSet<(AgentState, AgentState)>
        {
            (AgentState.Waiting, AgentState.Receiving), (AgentState.Waiting, AgentState.Stale), (AgentState.Waiting, AgentState.Stopped),
            (AgentState.Receiving, AgentState.Stale), (AgentState.Receiving, AgentState.Stopped),
            (AgentState.Stale, AgentState.Receiving), (AgentState.Stale, AgentState.Waiting), (AgentState.Stale, AgentState.Stopped),
        };

        foreach (var from in All)
            foreach (var to in All)
                Assert.Equal(allowed.Contains((from, to)), AgentStates.CanMove(from, to));
    }

    [Theory]
    [InlineData("Waiting", "Receiving", LogLevel.Information)]
    [InlineData("Waiting", "Stale", LogLevel.Warning)]
    [InlineData("Receiving", "Stale", LogLevel.Warning)]
    [InlineData("Stale", "Receiving", LogLevel.Information)]
    [InlineData("Stale", "Waiting", LogLevel.Debug)]
    [InlineData("Waiting", "Stopped", LogLevel.Information)]
    [InlineData("Receiving", "Stopped", LogLevel.Information)]
    [InlineData("Stale", "Stopped", LogLevel.Information)]
    public void Going_stale_is_a_warning_and_data_arriving_or_the_end_is_a_line_of_information_and_the_rest_is_debug(string from, string to, LogLevel expected)
    {
        Assert.Equal(expected, AgentStates.LevelOf(Enum.Parse<AgentState>(from), Enum.Parse<AgentState>(to)));
    }
}
