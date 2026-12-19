using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Telegraf.Tests.TelegrafTestHelpers;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// A link's life: what it says about each move it makes, how it comes through a runtime that fails, a shutdown that comes at a bad
/// moment and many requests at once. Beyond what <see cref="TelegrafLinkTests"/> covers. No gateway needed.
/// </summary>
public sealed class TelegrafLinkLifecycleTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);
    private readonly List<TelegrafLink> _links = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var link in _links) await link.DisposeAsync();
    }

    private TelegrafLink Make(FakeAgentTags tags, FakeTimeProvider time, ILogger? log = null, int staleAfterSeconds = 60)
    {
        var link = new TelegrafLink(AgentConfig(staleAfterSeconds), tags, log ?? new LevelLogger(), time);
        _links.Add(link);
        return link;
    }

    private async Task<TelegrafLink> StartAsync(FakeAgentTags tags, FakeTimeProvider time, ILogger? log = null, int staleAfterSeconds = 60)
    {
        var link = Make(tags, time, log, staleAfterSeconds);
        link.Start();
        await link.RefreshBindingsAsync(default);
        return link;
    }

    private static string At(DateTimeOffset time) => ((time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100).ToString();

    // ---- what it says ----

    [Fact]
    public async Task Each_move_is_logged_once_with_the_connections_name_and_a_level_that_says_how_much_it_matters()
    {
        var log = new LevelLogger();
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(new FakeAgentTags(), time, log, staleAfterSeconds: 30);

        link.Ingest(Points("m x=1"));
        link.Ingest(Points("m x=2"));
        time.Advance(TimeSpan.FromSeconds(31));
        link.CheckState();
        link.CheckState();
        link.Ingest(Points("m x=3"));
        await link.DisposeAsync();
        await link.DisposeAsync();

        Assert.Equal(
            [
                (LogLevel.Information, "Telegraf connection Plant agent: waiting -> receiving"),
                (LogLevel.Warning, "Telegraf connection Plant agent: receiving -> stale"),
                (LogLevel.Information, "Telegraf connection Plant agent: stale -> receiving"),
                (LogLevel.Information, "Telegraf connection Plant agent: receiving -> stopped"),
            ],
            log.Moves());
    }

    [Fact]
    public async Task A_connection_that_was_renamed_logs_under_its_new_name()
    {
        var log = new LevelLogger();
        var link = await StartAsync(new FakeAgentTags(), new FakeTimeProvider(T0), log);

        link.UpdateConfig(AgentConfig(name: "Renamed"));
        link.Ingest(Points("m x=1"));

        Assert.Equal("Telegraf connection Renamed: waiting -> receiving", Assert.Single(log.Moves()).Message);
        Assert.Equal("Renamed", link.Config.Name);
    }

    [Fact]
    public async Task A_link_that_never_got_a_point_logs_its_going_stale_as_a_warning_and_the_end_as_information()
    {
        var log = new LevelLogger();
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(new FakeAgentTags(), time, log, staleAfterSeconds: 5);

        time.Advance(TimeSpan.FromSeconds(5));
        link.CheckState();
        await link.DisposeAsync();

        Assert.Equal(
            [(LogLevel.Warning, "Telegraf connection Plant agent: waiting -> stale"), (LogLevel.Information, "Telegraf connection Plant agent: stale -> stopped")],
            log.Moves());
    }

    [Fact]
    public async Task The_time_of_the_last_move_the_last_data_and_the_reading_of_the_state_are_the_ones_the_status_shows()
    {
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(new FakeAgentTags(), time, staleAfterSeconds: 30);
        Assert.Equal(T0, link.StateChangedAt);
        Assert.Null(link.LastReceivedAt);
        Assert.False(link.Connected);
        Assert.Null(link.LastError);

        time.Advance(TimeSpan.FromSeconds(10));
        // A point stamped long ago is still data that arrived now.
        link.Ingest(Points($"m x=1 {At(T0.AddDays(-1))}"));
        Assert.Equal(T0.AddSeconds(10), link.LastReceivedAt);
        Assert.Equal(T0.AddSeconds(10), link.StateChangedAt);
        Assert.True(link.Connected);
        Assert.Null(link.LastError);

        time.Advance(TimeSpan.FromSeconds(5));
        link.Ingest(Points("m x=2"));
        Assert.Equal(T0.AddSeconds(10), link.StateChangedAt);
        Assert.Equal(T0.AddSeconds(15), link.LastReceivedAt);

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(link.Connected);
        Assert.Equal("No data from the agent for 30 s", link.LastError);
        Assert.Equal(T0.AddSeconds(45), link.StateChangedAt);
    }

    [Fact]
    public async Task Only_data_that_could_be_read_counts_as_data()
    {
        var link = await StartAsync(new FakeAgentTags(), new FakeTimeProvider(T0));

        link.Ingest([], rejected: 5);
        link.Ingest([]);

        Assert.Equal(AgentState.Waiting, link.State);
        Assert.Null(link.LastReceivedAt);
        Assert.Equal(5, link.RejectedLines);
        Assert.Equal(0, link.PointsReceived);
        Assert.Equal(0, link.Meter.MessagesPerSecond);
    }

    // ---- the minute a point may be ahead ----

    [Fact]
    public async Task A_point_exactly_a_minute_ahead_is_kept_and_one_a_tick_further_is_given_the_time_it_arrived()
    {
        var tags = new FakeAgentTags();
        var kept = tags.AddSeries("kept", "a", "", "x");
        var clamped = tags.AddSeries("clamped", "b", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points($"a x=1 {At(T0.AddMinutes(1))}"));
        Assert.Equal(0, link.FutureClamped);
        var late = Points("b x=2")[0] with { Timestamp = T0.AddMinutes(1).AddTicks(1) };
        link.Ingest([late]);

        Assert.True(await UntilAsync(() => tags.PublishedCount(kept) == 1 && tags.PublishedCount(clamped) == 1));
        Assert.Equal(T0.AddMinutes(1), tags.Of(kept)[0].At);
        Assert.Equal(T0, tags.Of(clamped)[0].At);
        Assert.Equal(1, link.FutureClamped);
        Assert.True(link.Catalog.TryGet(new SeriesId("b", "", "x"), out var entry));
        Assert.Equal(T0, entry.PointTime);
    }

    // ---- a runtime that fails ----

    [Fact]
    public async Task A_refresh_that_fails_is_logged_and_tried_again_by_the_watchdog_until_the_tags_are_read()
    {
        var log = new LevelLogger();
        var tags = new FakeAgentTags { FailListings = 2 };
        var tag = tags.AddSeries("v", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, log, staleAfterSeconds: 0);
        Assert.Equal(0, link.TagCount);
        link.Ingest(Points("m x=7"));

        // The watchdog asks again every second of the clock the link was given; the timer is made a moment after Start.
        var published = await UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return tags.PublishedCount(tag) == 1;
        });

        Assert.True(published);
        Assert.Equal(1, link.TagCount);
        Assert.Equal(7.0, tags.Latest(tag)!.Value.Value);
        Assert.Equal(2, log.Snapshot().Count(entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Could not read the tags of Telegraf connection Plant agent", StringComparison.Ordinal)));
        Assert.All(log.Snapshot().Where(entry => entry.Level == LogLevel.Warning), entry => Assert.IsType<IOException>(entry.Error));
    }

    [Fact]
    public async Task A_refresh_that_is_asked_to_stop_stops_without_a_warning_and_without_throwing()
    {
        var log = new LevelLogger();
        var tags = new FakeAgentTags();
        var link = Make(tags, new FakeTimeProvider(T0), log);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await link.RefreshBindingsAsync(cancelled.Token);

        Assert.DoesNotContain(log.Snapshot(), entry => entry.Level >= LogLevel.Warning);
        Assert.Equal(0, link.TagCount);
    }

    [Fact]
    public async Task A_tag_whose_value_the_store_refuses_does_not_stop_the_values_of_the_others_or_its_own_next_one()
    {
        var log = new LevelLogger();
        var tags = new FakeAgentTags();
        var refused = tags.AddSeries("refused", "m", "", "a");
        var taken = tags.AddSeries("taken", "m", "", "b");
        var link = await StartAsync(tags, new FakeTimeProvider(T0), log);
        tags.FailPublishing[refused] = true;

        link.Ingest(Points("m a=1,b=1"));
        Assert.True(await UntilAsync(() => tags.PublishedCount(taken) == 1 && log.Snapshot().Any(entry => entry.Level == LogLevel.Warning)));
        tags.FailPublishing.Clear();
        link.Ingest(Points("m a=2,b=2"));

        Assert.True(await UntilAsync(() => tags.PublishedCount(refused) == 1 && tags.PublishedCount(taken) == 2));
        Assert.Equal(2.0, tags.Latest(refused)!.Value.Value);
        var warning = Assert.Single(log.Snapshot(), entry => entry.Level == LogLevel.Warning);
        Assert.Equal($"Could not store a value for tag {refused}", warning.Message);
        Assert.IsType<IOException>(warning.Error);
    }

    [Fact]
    public async Task A_link_that_is_shut_down_while_a_publish_is_stuck_still_stops_and_lets_go_of_what_was_queued()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        tags.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Ingest(Points("m x=1"));
        link.Ingest(Points("m x=2"));

        await link.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AgentState.Stopped, link.State);
        Assert.Equal(0, tags.PublishedCount(tag));
    }

    [Fact]
    public async Task A_link_that_is_never_started_can_be_shut_down_and_a_link_shut_down_twice_logs_its_end_once()
    {
        var log = new LevelLogger();
        var link = Make(new FakeAgentTags(), new FakeTimeProvider(T0), log);

        await link.DisposeAsync();
        await link.DisposeAsync();

        Assert.Equal([(LogLevel.Information, "Telegraf connection Plant agent: waiting -> stopped")], log.Moves());
    }

    // ---- a tag that is changed ----

    [Fact]
    public async Task A_tag_whose_binding_names_another_series_follows_that_one_and_is_given_its_last_value()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("t", "m", "", "a");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        link.Ingest(Points("m a=1,b=2"));
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag) == 1));

        tags.AddSeries("t", "m", "", "b");
        await link.RefreshBindingsAsync(default);
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag) == 2));
        link.Ingest(Points("m a=9,b=3"));

        Assert.True(await UntilAsync(() => tags.PublishedCount(tag) == 3));
        Assert.Equal([1.0, 2.0, 3.0], tags.Of(tag).Select(entry => entry.Value.Value));
        Assert.Equal(1, link.TagCount);
    }

    [Fact]
    public async Task A_tag_whose_binding_stops_making_sense_reads_bad_with_the_reason_and_follows_its_series_again_when_it_is_mended()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("t", "m", "", "a");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        link.Ingest(Points("m a=1"));
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag, ScadexQualityCode.Good) == 1));

        tags.Add("t", new { measurement = "m" });
        await link.RefreshBindingsAsync(default);
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag, ScadexQualityCode.Bad) == 1));
        link.Ingest(Points("m a=2"));

        Assert.Equal("The tag needs a field: the name of one value of the measurement.", tags.Latest(tag)!.Quality.Detail);
        Assert.Equal(1.0, tags.Latest(tag)!.Value.Value);
        Assert.Equal(1, link.TagCount);

        tags.AddSeries("t", "m", "", "a");
        await link.RefreshBindingsAsync(default);
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag, ScadexQualityCode.Good) == 2));
        Assert.Equal(2.0, tags.Latest(tag)!.Value.Value);
        Assert.Equal(ScadexQualityCode.Good, tags.Latest(tag)!.Quality.Code);
    }

    // ---- many at once ----

    [Fact]
    public async Task Requests_that_arrive_at_the_same_time_are_all_counted_in_the_catalog_and_the_totals()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "host=h", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++) link.Ingest(Points($"m,host=h x={writer * 1000 + i} {At(T0.AddSeconds(-100))}\nm,host=w{writer} y=1"));
        })));

        Assert.Equal(8000, link.PointsReceived);
        Assert.True(link.Catalog.TryGet(new SeriesId("m", "host=h", "x"), out var series));
        Assert.Equal(4000, series.Points);
        Assert.Equal(9, link.Catalog.Count);
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag) + link.DroppedSamples + link.OutOfOrder >= 4000));
        Assert.Equal(AgentState.Receiving, link.CheckState());
    }

    [Fact]
    public async Task Ingesting_while_the_bindings_are_changed_never_loses_a_point_or_throws()
    {
        var tags = new FakeAgentTags();
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        var stop = false;
        var churn = Task.Run(async () =>
        {
            for (var i = 0; !Volatile.Read(ref stop); i++)
            {
                var id = tags.AddSeries($"t{i % 20}", "m", "", "x");
                await link.RefreshBindingsAsync(default);
                if (i % 3 == 0) tags.Remove(id);
            }
        });

        for (var i = 0; i < 2000; i++) link.Ingest(Points($"m x={i}"));
        Volatile.Write(ref stop, true);
        await churn;

        Assert.Equal(2000, link.PointsReceived);
        Assert.True(link.Catalog.TryGet(new SeriesId("m", "", "x"), out var entry));
        Assert.Equal(2000, entry.Points);
    }
}
