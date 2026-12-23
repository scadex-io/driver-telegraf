using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Scadex.Modules.Telegraf;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Telegraf.Tests.TelegrafTestHelpers;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>A link's rules for what reaches a tag: which series, in what order, of what type, and what a silent agent does. No gateway needed.</summary>
public sealed class TelegrafLinkTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);
    private readonly List<TelegrafLink> _links = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var link in _links) await link.DisposeAsync();
    }

    private async Task<TelegrafLink> StartAsync(FakeAgentTags tags, FakeTimeProvider time, int staleAfterSeconds = 60)
    {
        var link = new TelegrafLink(AgentConfig(staleAfterSeconds), tags, NullLogger.Instance, time);
        _links.Add(link);
        link.Start();
        await link.RefreshBindingsAsync(default);
        return link;
    }

    private static string At(DateTimeOffset time) => ((time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100).ToString();

    private static async Task<bool> PublishedAsync(FakeAgentTags tags, string tag, int count, ScadexQualityCode? quality = null) =>
        await UntilAsync(() => tags.PublishedCount(tag, quality) >= count);

    [Fact]
    public async Task A_bound_series_is_published_as_the_tags_value_at_the_time_the_agent_gave_it()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("usage", "cpu", "cpu=cpu0,host=h", "usage_idle");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        link.Ingest(Points($"cpu,host=h,cpu=cpu0 usage_idle=87.25 {At(T0.AddSeconds(-5))}"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        var published = Assert.Single(tags.Of(tag));
        Assert.Equal(87.25, published.Value.Value);
        Assert.Equal(ScadexQualityCode.Good, published.Quality.Code);
        Assert.Equal(T0.AddSeconds(-5), published.At);
    }

    [Fact]
    public async Task A_point_with_no_time_is_stamped_when_it_arrives()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        time.Advance(TimeSpan.FromSeconds(3));
        link.Ingest(Points("m x=1"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        Assert.Equal(T0.AddSeconds(3), tags.Of(tag)[0].At);
    }

    [Fact]
    public async Task A_series_no_tag_follows_is_counted_in_the_catalog_and_published_nowhere()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("usage", "cpu", "", "usage_idle");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points("cpu usage_idle=1,usage_user=2\nmem used=3i"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        await Task.Delay(100);
        Assert.Single(tags.Published);
        Assert.Equal(3, link.Catalog.Count);
        Assert.Equal(2, link.PointsReceived);
    }

    [Fact]
    public async Task The_match_is_exact_so_a_series_with_more_tags_is_another_series()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("usage", "cpu", "host=h", "usage_idle");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points("cpu,host=h,cpu=cpu0 usage_idle=1\ncpu usage_idle=2\ncpu,host=h usage_idle=3"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        await Task.Delay(100);
        Assert.Equal(3.0, Assert.Single(tags.Of(tag)).Value.Value);
    }

    [Fact]
    public async Task Two_tags_may_follow_the_same_series()
    {
        var tags = new FakeAgentTags();
        var a = tags.AddSeries("a", "m", "", "x");
        var b = tags.AddSeries("b", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points("m x=4"));

        Assert.True(await PublishedAsync(tags, a, 1));
        Assert.True(await PublishedAsync(tags, b, 1));
    }

    [Fact]
    public async Task A_point_older_than_the_last_one_published_is_dropped_and_counted_so_it_never_replaces_a_newer_value()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points($"m x=1 {At(T0.AddSeconds(-10))}"));
        link.Ingest(Points($"m x=2 {At(T0.AddSeconds(-5))}"));
        // A back-fill after a restart of the agent: older than what is already there.
        link.Ingest(Points($"m x=0 {At(T0.AddSeconds(-30))}"));
        link.Ingest(Points($"m x=3 {At(T0.AddSeconds(-1))}"));

        Assert.True(await PublishedAsync(tags, tag, 3));
        await Task.Delay(100);
        Assert.Equal([1.0, 2.0, 3.0], tags.Of(tag).Select(entry => entry.Value.Value));
        Assert.Equal(1, link.OutOfOrder);
        Assert.Equal(3.0, tags.Latest(tag)!.Value.Value);
    }

    [Fact]
    public async Task A_point_with_the_same_time_as_the_last_is_not_out_of_order()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points($"m x=1 {At(T0)}"));
        link.Ingest(Points($"m x=2 {At(T0)}"));

        Assert.True(await PublishedAsync(tags, tag, 2));
        Assert.Equal(0, link.OutOfOrder);
    }

    [Fact]
    public async Task The_values_of_one_tag_are_published_in_the_order_they_arrived()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest([.. Enumerable.Range(0, 2000).Select(i => Points($"m x={i} {At(T0.AddMilliseconds(i - 5000))}")[0])]);

        Assert.True(await PublishedAsync(tags, tag, 2000));
        Assert.Equal(Enumerable.Range(0, 2000).Select(i => (double)i), tags.Of(tag).Select(entry => (double)entry.Value.Value!));
    }

    [Fact]
    public async Task A_point_a_little_ahead_is_kept_as_it_is()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        link.Ingest(Points($"m x=1 {At(T0.AddSeconds(30))}"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        Assert.Equal(T0.AddSeconds(30), tags.Of(tag)[0].At);
        Assert.Equal(0, link.FutureClamped);
    }

    [Fact]
    public async Task A_point_far_ahead_on_its_own_reads_as_now()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points($"m x=2 {At(T0.AddHours(1))}"));

        Assert.True(await PublishedAsync(tags, tag, 1));
        Assert.Equal(T0, tags.Of(tag)[0].At);
        Assert.Equal(1, link.FutureClamped);
    }

    // ---- types ----

    [Fact]
    public async Task A_field_that_no_longer_fits_the_tags_type_publishes_bad_with_the_reason_and_keeps_the_last_value()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("count", "m", "", "n", dataType: 8);
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        link.Ingest(Points($"m n=5i {At(T0.AddSeconds(-3))}"));
        Assert.True(await PublishedAsync(tags, tag, 1));
        Assert.Equal(5L, tags.Latest(tag)!.Value.Value);

        link.Ingest(Points($"m n=5.5 {At(T0.AddSeconds(-2))}"));
        Assert.True(await PublishedAsync(tags, tag, 1, ScadexQualityCode.Bad));
        var bad = tags.Latest(tag)!;
        Assert.Equal(ScadexQualityCode.Bad, bad.Quality.Code);
        Assert.Contains("a float", bad.Quality.Detail);
        Assert.Contains("Int64", bad.Quality.Detail);
        Assert.Equal(5L, bad.Value.Value);

        link.Ingest(Points($"m n=6i {At(T0.AddSeconds(-1))}"));
        Assert.True(await PublishedAsync(tags, tag, 2, ScadexQualityCode.Good));
        Assert.Equal(6L, tags.Latest(tag)!.Value.Value);
        Assert.Equal(ScadexQualityCode.Good, tags.Latest(tag)!.Quality.Code);
    }

    [Theory]
    [InlineData(11, "m x=5i", ScadexQualityCode.Good, 5.0)]
    [InlineData(11, "m x=5u", ScadexQualityCode.Good, 5.0)]
    [InlineData(11, "m x=5.5", ScadexQualityCode.Good, 5.5)]
    [InlineData(10, "m x=5i", ScadexQualityCode.Good, 5.0)]
    [InlineData(11, "m x=t", ScadexQualityCode.Bad, null)]
    [InlineData(11, "m x=\"5\"", ScadexQualityCode.Bad, null)]
    [InlineData(8, "m x=5u", ScadexQualityCode.Good, 5L)]
    [InlineData(8, "m x=18446744073709551615u", ScadexQualityCode.Bad, null)]
    [InlineData(8, "m x=5", ScadexQualityCode.Bad, null)]
    [InlineData(6, "m x=2147483647i", ScadexQualityCode.Good, 2147483647L)]
    [InlineData(6, "m x=2147483648i", ScadexQualityCode.Bad, null)]
    [InlineData(9, "m x=5i", ScadexQualityCode.Good, 5UL)]
    [InlineData(9, "m x=-5i", ScadexQualityCode.Bad, null)]
    [InlineData(9, "m x=18446744073709551615u", ScadexQualityCode.Good, 18446744073709551615UL)]
    [InlineData(7, "m x=4294967295u", ScadexQualityCode.Good, 4294967295UL)]
    [InlineData(7, "m x=4294967296u", ScadexQualityCode.Bad, null)]
    [InlineData(1, "m x=f", ScadexQualityCode.Good, false)]
    [InlineData(1, "m x=1i", ScadexQualityCode.Bad, null)]
    [InlineData(12, "m x=\"on\"", ScadexQualityCode.Good, "on")]
    [InlineData(12, "m x=1", ScadexQualityCode.Bad, null)]
    [InlineData(13, "m x=1", ScadexQualityCode.Bad, null)]
    [InlineData(0, "m x=\"free\"", ScadexQualityCode.Good, "free")]
    [InlineData(0, "m x=7i", ScadexQualityCode.Good, 7L)]
    public async Task What_the_agent_sends_has_to_fit_the_data_type_of_the_tag(int dataType, string line, ScadexQualityCode expected, object? value)
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("t", "m", "", "x", dataType: dataType == 0 ? null : dataType);
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points(line));

        Assert.True(await PublishedAsync(tags, tag, 1));
        var published = tags.Of(tag)[0];
        Assert.Equal(expected, published.Quality.Code);
        if (expected == ScadexQualityCode.Good) Assert.Equal(value, published.Value.Value);
        else Assert.False(string.IsNullOrWhiteSpace(published.Quality.Detail));
    }

    // ---- a silent agent ----

    [Fact]
    public async Task When_nothing_arrives_for_the_stale_limit_the_tags_go_bad_keeping_their_last_value_and_the_connection_reads_as_down()
    {
        var tags = new FakeAgentTags();
        var a = tags.AddSeries("a", "m", "", "x");
        var b = tags.AddSeries("b", "m", "", "y");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 30);

        time.Advance(TimeSpan.FromSeconds(5));
        link.Ingest(Points("m x=1,y=2"));
        Assert.True(await PublishedAsync(tags, a, 1));
        Assert.True(await PublishedAsync(tags, b, 1));
        Assert.True(link.Connected);
        Assert.Null(link.LastError);

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(AgentState.Receiving, link.CheckState());
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(AgentState.Stale, link.CheckState());

        Assert.True(await PublishedAsync(tags, a, 1, ScadexQualityCode.Bad));
        Assert.True(await PublishedAsync(tags, b, 1, ScadexQualityCode.Bad));
        foreach (var (tag, value) in new[] { (a, 1.0), (b, 2.0) })
        {
            var latest = tags.Latest(tag)!;
            Assert.Equal(ScadexQualityCode.Bad, latest.Quality.Code);
            Assert.Equal("No data from the agent for 30 s", latest.Quality.Detail);
            Assert.Equal(value, latest.Value.Value);
        }
        Assert.False(link.Connected);
        Assert.Equal("No data from the agent for 30 s", link.LastError);
    }

    [Fact]
    public async Task Going_stale_is_marked_once_and_data_makes_the_tags_good_again()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("a", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 10);
        link.Ingest(Points("m x=1"));
        Assert.True(await PublishedAsync(tags, tag, 1));

        time.Advance(TimeSpan.FromSeconds(11));
        link.CheckState();
        link.CheckState();
        time.Advance(TimeSpan.FromSeconds(5));
        link.CheckState();
        Assert.True(await PublishedAsync(tags, tag, 1, ScadexQualityCode.Bad));
        await Task.Delay(100);
        Assert.Equal(1, tags.PublishedCount(tag, ScadexQualityCode.Bad));

        link.Ingest(Points("m x=2"));
        Assert.True(await PublishedAsync(tags, tag, 2, ScadexQualityCode.Good));
        Assert.Equal(ScadexQualityCode.Good, tags.Latest(tag)!.Quality.Code);
        Assert.Equal(AgentState.Receiving, link.CheckState());
        Assert.True(link.Connected);
    }

    [Fact]
    public async Task An_agent_that_never_comes_is_waiting_and_then_stale_counted_from_the_start()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("a", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 20);

        Assert.Equal(AgentState.Waiting, link.CheckState());
        Assert.False(link.Connected);
        Assert.Null(link.LastError);

        time.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(AgentState.Stale, link.CheckState());
        Assert.True(await PublishedAsync(tags, tag, 1, ScadexQualityCode.Bad));
        Assert.Equal(ScadexValueKind.Null, tags.Latest(tag)!.Value.Kind);
        Assert.Equal("No data from the agent for 20 s", link.LastError);
    }

    [Fact]
    public async Task A_stale_limit_of_zero_never_goes_stale()
    {
        var tags = new FakeAgentTags();
        tags.AddSeries("a", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 0);
        link.Ingest(Points("m x=1"));

        time.Advance(TimeSpan.FromDays(3));

        Assert.Equal(AgentState.Receiving, link.CheckState());
        Assert.True(link.Connected);
    }

    [Fact]
    public async Task A_new_stale_limit_takes_effect_without_a_new_link()
    {
        var tags = new FakeAgentTags();
        tags.AddSeries("a", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 600);
        link.Ingest(Points("m x=1"));
        time.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal(AgentState.Receiving, link.CheckState());

        link.UpdateConfig(AgentConfig(staleAfterSeconds: 60));

        Assert.Equal(AgentState.Stale, link.State);
        link.UpdateConfig(AgentConfig(staleAfterSeconds: 0));
        Assert.Equal(AgentState.Receiving, link.State);
    }

    [Fact]
    public async Task A_tag_made_while_the_agent_is_silent_reads_bad_too()
    {
        var tags = new FakeAgentTags();
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 10);
        link.Ingest(Points("m x=1"));
        time.Advance(TimeSpan.FromSeconds(11));
        link.CheckState();

        var tag = tags.AddSeries("late", "m", "", "x");
        await link.RefreshBindingsAsync(default);

        Assert.True(await PublishedAsync(tags, tag, 1, ScadexQualityCode.Bad));
        Assert.Equal(ScadexQualityCode.Bad, tags.Latest(tag)!.Quality.Code);
    }

    // ---- tags ----

    [Fact]
    public async Task A_tag_made_after_the_series_arrived_gets_the_last_value_the_agent_sent_without_waiting_for_the_next()
    {
        var tags = new FakeAgentTags();
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);
        link.Ingest(Points($"cpu,host=h idle=91.5,user=3i {At(T0.AddSeconds(-4))}"));

        var tag = tags.AddSeries("idle", "cpu", "host=h", "idle", dataType: 11);
        await link.RefreshBindingsAsync(default);

        Assert.True(await PublishedAsync(tags, tag, 1));
        var published = tags.Of(tag)[0];
        Assert.Equal(91.5, published.Value.Value);
        Assert.Equal(ScadexQualityCode.Good, published.Quality.Code);
        Assert.Equal(T0.AddSeconds(-4), published.At);
    }

    [Fact]
    public async Task A_restart_gives_a_tag_the_last_value_again_and_takes_its_data_type_as_it_is_now()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("n", "m", "", "n", dataType: 8);
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        link.Ingest(Points("m n=5i"));
        Assert.True(await PublishedAsync(tags, tag, 1));

        await link.RefreshBindingsAsync(default, restart: [tag]);

        Assert.True(await PublishedAsync(tags, tag, 2));
        Assert.Equal(5L, tags.Latest(tag)!.Value.Value);
    }

    [Fact]
    public async Task A_tag_that_is_switched_off_or_removed_gets_nothing_and_a_broken_binding_reads_bad_with_the_reason()
    {
        var tags = new FakeAgentTags();
        var off = tags.AddSeries("off", "m", "", "x", enabled: false);
        var gone = tags.AddSeries("gone", "m", "", "x");
        var broken = tags.Add("broken", new { field = "x" });
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        Assert.True(await PublishedAsync(tags, broken, 1, ScadexQualityCode.Bad));
        Assert.Contains("measurement", tags.Latest(broken)!.Quality.Detail);

        tags.Remove(gone);
        await link.RefreshBindingsAsync(default);
        link.Ingest(Points("m x=1"));
        await Task.Delay(150);

        Assert.Equal(0, tags.PublishedCount(off));
        Assert.Equal(0, tags.PublishedCount(gone));
        Assert.Equal(1, link.TagCount);
    }

    [Fact]
    public async Task A_broken_binding_is_not_marked_stale_over_its_own_reason()
    {
        var tags = new FakeAgentTags();
        var broken = tags.Add("broken", new { measurement = "m" });
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time, staleAfterSeconds: 5);
        Assert.True(await PublishedAsync(tags, broken, 1, ScadexQualityCode.Bad));

        time.Advance(TimeSpan.FromSeconds(6));
        link.CheckState();
        await Task.Delay(150);

        Assert.Contains("field", tags.Latest(broken)!.Quality.Detail);
        Assert.Equal(1, tags.PublishedCount(broken));
    }

    // ---- backpressure ----

    [Fact]
    public async Task A_queue_that_fills_drops_the_oldest_samples_and_counts_them_and_the_newest_still_arrive()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tags.Gate = gate;

        const int total = 40_000;
        link.Ingest([.. Enumerable.Range(0, total).Select(i => Points($"m x={i} {At(T0.AddMilliseconds(i - 100_000))}")[0])]);

        Assert.True(link.DroppedSamples >= total - TelegrafLink.QueueCapacity - 256, $"dropped {link.DroppedSamples}");
        Assert.True(link.DroppedSamples <= total - TelegrafLink.QueueCapacity);
        tags.Gate = null;
        gate.SetResult();
        Assert.True(await UntilAsync(() => tags.Latest(tag) is { } latest && (double)latest.Value.Value! == total - 1, 20_000));
        var kept = tags.Of(tag).Select(entry => (double)entry.Value.Value!).ToList();
        Assert.Equal(kept.OrderBy(value => value), kept);
        Assert.Equal(total - link.DroppedSamples, kept.Count);
    }

    [Fact]
    public async Task Requests_are_not_held_up_by_a_runtime_that_is_slow_to_publish()
    {
        var tags = new FakeAgentTags();
        tags.AddSeries("v", "m", "", "x");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));
        tags.Gate = new TaskCompletionSource();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 200; i++) link.Ingest(Points($"m x={i}"));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"ingest waited {watch.Elapsed}");
        tags.Gate.SetResult();
    }

    // ---- what the connection reports ----

    [Fact]
    public async Task The_meter_counts_values_and_the_quality_of_each_tag()
    {
        var tags = new FakeAgentTags();
        var good = tags.AddSeries("good", "m", "", "x");
        var bad = tags.AddSeries("bad", "m", "", "y", dataType: 1);
        var waiting = tags.AddSeries("waiting", "m", "", "z");
        var link = await StartAsync(tags, new FakeTimeProvider(T0));

        link.Ingest(Points("m x=1,y=2i"));
        Assert.True(await PublishedAsync(tags, good, 1));
        Assert.True(await PublishedAsync(tags, bad, 1));
        // A value is on the meter just after it is published.
        await UntilAsync(() => link.Meter.Details(link.BoundTagIds, withMessages: true) is var seen && Equals(seen["good"].Value, 1L) && Equals(seen["bad"].Value, 1L));

        var details = link.Meter.Details(link.BoundTagIds, withMessages: true);
        Assert.Equal(1L, details["good"].Value);
        Assert.Equal(1L, details["bad"].Value);
        Assert.Equal(1L, details["waiting"].Value);
        Assert.Contains("messagesPerSecond", details.Keys);
        Assert.Equal(3, link.TagCount);
        Assert.Contains(waiting, link.BoundTagIds);
    }

    [Fact]
    public async Task Lines_that_were_refused_are_counted()
    {
        var link = await StartAsync(new FakeAgentTags(), new FakeTimeProvider(T0));

        link.Ingest(Points("m x=1"), rejected: 3);

        Assert.Equal(3, link.RejectedLines);
        Assert.Equal(1, link.PointsReceived);
    }

    [Fact]
    public async Task A_stopped_link_stays_stopped_and_takes_nothing()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x");
        var time = new FakeTimeProvider(T0);
        var link = await StartAsync(tags, time);

        await link.DisposeAsync();
        link.Ingest(Points("m x=1"));
        time.Advance(TimeSpan.FromHours(1));

        Assert.Equal(AgentState.Stopped, link.CheckState());
        await Task.Delay(100);
        Assert.Equal(0, tags.PublishedCount(tag));
    }

    // ---- the words and the moves ----

    [Fact]
    public void The_states_keep_the_words_the_status_shows()
    {
        Assert.Equal(["waiting", "receiving", "stale", "stopped"], Enum.GetValues<AgentState>().Select(state => state.Wire()));
    }

    [Theory]
    [InlineData(null, 60, 59, "Waiting")]
    [InlineData(null, 60, 60, "Stale")]
    [InlineData(10, 60, 69, "Receiving")]
    [InlineData(10, 60, 70, "Stale")]
    [InlineData(10, 0, 100000, "Receiving")]
    [InlineData(null, 0, 100000, "Waiting")]
    public void The_state_follows_the_clock_and_the_last_data(int? receivedAtSecond, int limit, int nowSecond, string expected)
    {
        var received = receivedAtSecond is { } second ? T0.AddSeconds(second) : (DateTimeOffset?)null;

        Assert.Equal(Enum.Parse<AgentState>(expected), AgentStates.Of(T0, received, limit, T0.AddSeconds(nowSecond)));
    }

    [Fact]
    public void Stopped_is_the_end_and_the_moves_are_the_ones_a_connection_can_make()
    {
        var all = Enum.GetValues<AgentState>();
        foreach (var to in all) Assert.False(AgentStates.CanMove(AgentState.Stopped, to));
        foreach (var from in all.Where(state => state != AgentState.Stopped)) Assert.True(AgentStates.CanMove(from, AgentState.Stopped));
        Assert.True(AgentStates.CanMove(AgentState.Waiting, AgentState.Receiving));
        Assert.True(AgentStates.CanMove(AgentState.Waiting, AgentState.Stale));
        Assert.True(AgentStates.CanMove(AgentState.Receiving, AgentState.Stale));
        Assert.True(AgentStates.CanMove(AgentState.Stale, AgentState.Receiving));
        Assert.False(AgentStates.CanMove(AgentState.Receiving, AgentState.Waiting));
        Assert.False(AgentStates.CanMove(AgentState.Waiting, AgentState.Waiting));
    }
}
