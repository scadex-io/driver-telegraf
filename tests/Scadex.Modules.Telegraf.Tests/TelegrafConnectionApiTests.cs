using System.Text.Json;
using Scadex.Sdk.Drivers;
using Microsoft.AspNetCore.Http;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Telegraf.Tests.TelegrafTestHelpers;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// The module as a driver the gateway manages: how its connections are made, kept and ended, what it does with them when it starts and
/// stops, and what browse, discover and test say beyond what <see cref="TelegrafModuleTests"/> covers. No gateway needed.
/// </summary>
public sealed class TelegrafConnectionApiTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    // ---- making a connection ----

    [Fact]
    public async Task A_connection_made_without_saying_whether_it_is_on_is_on_and_is_stamped_with_the_time_it_was_made()
    {
        await using var host = await TelegrafHarness.StartAsync();
        host.Time.Advance(TimeSpan.FromMinutes(3));

        var created = await host.Module.CreateConnectionAsync(new CreateDriverConnection("  Plant  ", null, Json("{}")), default);

        Assert.True(created.Enabled);
        Assert.Equal("Plant", created.Name);
        Assert.Equal(TelegrafHarness.Start.AddMinutes(3), created.CreatedAt);
        Assert.Equal(created.CreatedAt, created.UpdatedAt);
        Assert.True(Guid.TryParse(created.Id, out _));
        Assert.Equal(204, (await host.PostAsync(created.Id, "m x=1")).Status);
    }

    [Fact]
    public async Task Each_connection_gets_an_id_of_its_own_and_the_names_are_compared_without_case_or_padding()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var a = await host.CreateAsync("Plant");
        var b = await host.CreateAsync("Other");

        Assert.NotEqual(a.Id, b.Id);
        Assert.Contains("already exists", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("PLANT"))).Message);
        Assert.Contains("already exists", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("  plant "))).Message);
        Assert.Contains("'Plant'", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("Plant"))).Message);
        Assert.Equal(2, (await host.Module.ListConnectionsAsync(default)).Count);
    }

    [Fact]
    public async Task What_is_stored_is_the_configuration_without_the_path_which_is_only_shown()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await using var host = await TelegrafHarness.StartAsync(context);

        var created = await host.CreateAsync("Plant", staleAfterSeconds: 45);

        var stored = JsonDocument.Parse((await context.State.GetAsync($"connections/{created.Id}"))!.Json).RootElement;
        Assert.Equal(created.Id, stored.GetProperty("id").GetString());
        Assert.Equal("Plant", stored.GetProperty("name").GetString());
        Assert.Equal(45, stored.GetProperty("staleAfterSeconds").GetInt32());
        Assert.False(stored.TryGetProperty("url", out _));
        Assert.Equal($"/api/v1/modules/{TelegrafModule.ModuleId}/ingest/{created.Id}", created.Configuration.GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_connection_that_is_refused_leaves_nothing_behind()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await using var host = await TelegrafHarness.StartAsync(context);

        await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("Bad", staleAfterSeconds: 99_999));

        Assert.Empty(await context.State.ListAsync("connections/"));
        Assert.Empty(await host.Module.GetConnectionStatesAsync(default));
    }

    // ---- changing a connection ----

    [Fact]
    public async Task An_update_changes_what_it_names_keeps_what_it_leaves_out_and_moves_the_time_it_was_changed()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant", staleAfterSeconds: 45);
        host.Time.Advance(TimeSpan.FromHours(1));

        var renamed = await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection("Plant 2", null, null), default);
        var retimed = await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, null, Json("""{"staleAfterSeconds":90}""")), default);

        Assert.Equal("Plant 2", renamed!.Name);
        Assert.Equal(45, renamed.Configuration.GetProperty("staleAfterSeconds").GetInt32());
        Assert.Equal(created.CreatedAt, renamed.CreatedAt);
        Assert.Equal(created.CreatedAt.AddHours(1), renamed.UpdatedAt);
        Assert.Equal("Plant 2", retimed!.Name);
        Assert.Equal(90, retimed.Configuration.GetProperty("staleAfterSeconds").GetInt32());
        var read = await host.Module.GetConnectionAsync(created.Id, default);
        Assert.Equal("Plant 2", read!.Name);
        Assert.Equal(90, read.Configuration.GetProperty("staleAfterSeconds").GetInt32());
    }

    [Fact]
    public async Task A_connection_may_be_given_its_own_name_in_another_case_but_not_the_name_of_another()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var a = await host.CreateAsync("Plant");
        await host.CreateAsync("Other");

        Assert.Equal("PLANT", (await host.Module.UpdateConnectionAsync(a.Id, new UpdateDriverConnection("PLANT", null, null), default))!.Name);
        Assert.Contains("already exists", (await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Module.UpdateConnectionAsync(a.Id, new UpdateDriverConnection("other", null, null), default).AsTask())).Message);
        Assert.Equal("PLANT", (await host.Module.GetConnectionAsync(a.Id, default))!.Name);
    }

    [Fact]
    public async Task An_update_that_is_refused_changes_nothing_not_the_stored_connection_and_not_the_running_link()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await using var host = await TelegrafHarness.StartAsync(context);
        var created = await host.CreateAsync("Plant", staleAfterSeconds: 45);
        await host.PostAsync(created.Id, "m x=1");
        var before = (await context.State.GetAsync($"connections/{created.Id}"))!.Json;

        await Assert.ThrowsAsync<ArgumentException>(() => host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(" ", null, null), default).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, null, Json("""{"staleAfterSeconds":-3}""")), default).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, null, Json("""{"staleAfterSeconds":"soon"}""")), default).AsTask());

        Assert.Equal(before, (await context.State.GetAsync($"connections/{created.Id}"))!.Json);
        Assert.Single((await host.BrowseAsync(created.Id)).Items);
    }

    [Fact]
    public async Task Switching_a_connection_off_and_on_again_starts_its_catalog_from_nothing()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        await host.PostAsync(created.Id, "m x=1");
        Assert.Single((await host.BrowseAsync(created.Id)).Items);

        await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, false, null), default);
        Assert.Equal("unavailable", (await host.BrowseAsync(created.Id)).Status);
        var on = await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, true, null), default);

        Assert.True(on!.Enabled);
        Assert.Equal("ok", (await host.BrowseAsync(created.Id)).Status);
        Assert.Empty((await host.BrowseAsync(created.Id)).Items);
        Assert.Equal(204, (await host.PostAsync(created.Id, "n y=1")).Status);
    }

    [Fact]
    public async Task A_connection_that_is_changed_while_requests_arrive_never_loses_its_link_or_throws()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");

        var posts = Task.Run(async () =>
        {
            for (var i = 0; i < 300; i++) Assert.Equal(204, (await host.PostAsync(created.Id, $"m x={i}")).Status);
        });
        var updates = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
                await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection($"Plant {i}", null, Json("{\"staleAfterSeconds\":" + (30 + i) + "}")), default);
        });

        await Task.WhenAll(posts, updates);

        Assert.Equal(129, (await host.Module.GetConnectionAsync(created.Id, default))!.Configuration.GetProperty("staleAfterSeconds").GetInt32());
        Assert.Equal(300L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["points"].Value);
    }

    // ---- ending a connection ----

    [Fact]
    public async Task Deleting_a_connection_that_is_not_there_is_not_an_error_and_deleting_one_marks_its_tags_bad_with_the_reason()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        var tag = host.Tags.AddSeries("v", "m", "", "x", created.Id);
        await host.Module.BindingsChangedAsync([created.Id], default);
        await host.PostAsync(created.Id, "m x=1");
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));

        await host.Module.DeleteConnectionAsync("never-was", default);
        await host.Module.DeleteConnectionAsync(created.Id, default);

        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag, ScadexQualityCode.Bad) == 1));
        Assert.Equal("The connection was deleted.", host.Tags.Latest(tag)!.Quality.Detail);
        Assert.Equal(1.0, host.Tags.Latest(tag)!.Value.Value);
        Assert.Null(await host.Module.GetConnectionAsync(created.Id, default));
        Assert.Empty(await host.Module.GetConnectionStatesAsync(default));
    }

    [Fact]
    public async Task A_tag_that_never_had_a_value_is_marked_bad_with_no_value_and_one_that_is_already_bad_is_left_alone()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        var fresh = host.Tags.AddSeries("fresh", "m", "", "x", created.Id);
        var other = host.Tags.AddSeries("other", "m", "", "y", created.Id);
        await host.Module.BindingsChangedAsync([created.Id], default);
        await host.PostAsync(created.Id, "m y=2");
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(other) == 1));

        await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, false, null), default);
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(fresh, ScadexQualityCode.Bad) == 1 && host.Tags.PublishedCount(other, ScadexQualityCode.Bad) == 1));
        await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection("Plant again", false, null), default);

        Assert.Equal(ScadexValueKind.Null, host.Tags.Latest(fresh)!.Value.Kind);
        Assert.Equal(2.0, host.Tags.Latest(other)!.Value.Value);
        // The second time the connection is found off, a tag that is bad already is not written again. (Nothing to wait for, so a moment is given.)
        await Task.Delay(100);
        Assert.Equal(1, host.Tags.PublishedCount(fresh));
        Assert.Equal(2, host.Tags.PublishedCount(other));
    }

    [Fact]
    public async Task A_tag_that_is_switched_off_is_not_marked_when_its_connection_is()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        var tag = host.Tags.AddSeries("quiet", "m", "", "x", created.Id, enabled: false);
        var live = host.Tags.AddSeries("live", "m", "", "y", created.Id);

        await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, false, null), default);

        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(live, ScadexQualityCode.Bad) == 1));
        Assert.Equal(0, host.Tags.PublishedCount(tag));
    }

    // ---- starting and stopping ----

    [Fact]
    public async Task A_module_that_has_not_started_says_so_to_a_caller_who_asks_for_what_it_keeps()
    {
        var module = new TelegrafModule();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => module.ListConnectionsAsync(default).AsTask());

        Assert.Equal("The Telegraf module has not started.", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.GetConnectionAsync("x", default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.CreateConnectionAsync(new CreateDriverConnection("a", true, default), default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.GetConnectionStatesAsync(default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.ListLinkedTagsAsync("x", default).AsTask());

        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream();
        Assert.Equal(404, (await TelegrafHarness.ReadAsync(await module.Ingest("x", null, http.Request, default))).Status);
    }

    [Fact]
    public async Task A_module_that_is_stopped_takes_nothing_and_remembers_its_connections_for_when_it_is_started_again()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        var first = await TelegrafHarness.StartAsync(context);
        var created = await first.CreateAsync("Plant");
        await first.PostAsync(created.Id, "m x=1");

        await first.Module.StopAsync(default);

        Assert.Equal(404, (await first.PostAsync(created.Id, "m x=1")).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.Module.ListConnectionsAsync(default).AsTask());
        await using var second = await TelegrafHarness.StartAsync(context);
        Assert.Equal(created.Id, Assert.Single(await second.Module.ListConnectionsAsync(default)).Id);
        Assert.Equal(204, (await second.PostAsync(created.Id, "m x=1")).Status);
    }

    [Fact]
    public async Task The_same_module_started_again_after_it_was_stopped_runs_the_connections_it_finds()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        var host = await TelegrafHarness.StartAsync(context);
        var created = await host.CreateAsync("Plant");
        await host.Module.StopAsync(default);

        await host.Module.StartAsync(context, default);

        Assert.Equal(204, (await host.PostAsync(created.Id, "m x=1")).Status);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_connection_stored_as_switched_off_is_not_run_at_start_and_its_tags_are_marked_bad()
    {
        var tags = new FakeAgentTags();
        var tag = tags.AddSeries("v", "m", "", "x", "off");
        var context = new FakeAgentContext(Path.GetTempPath(), tags);
        await context.State.PutAsync("connections/off", JsonSerializer.Serialize(
            new TelegrafConnectionConfig("off", "Off", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), Web));

        await using var host = await TelegrafHarness.StartAsync(context);

        Assert.Equal(404, (await host.PostAsync("off", "m x=1")).Status);
        Assert.True(await UntilAsync(() => tags.PublishedCount(tag, ScadexQualityCode.Bad) == 1));
        Assert.Equal("The connection is disabled.", tags.Latest(tag)!.Quality.Detail);
        var state = Assert.Single(await host.Module.GetConnectionStatesAsync(default));
        Assert.False(state.Enabled);
        Assert.Equal(0, state.TagCount);
    }

    [Fact]
    public async Task A_stored_connection_that_cannot_be_read_does_not_stop_the_others_from_starting()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await context.State.PutAsync("connections/good", JsonSerializer.Serialize(new TelegrafConnectionConfig("good", "Good", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), Web));
        await context.State.PutAsync("connections/null", "null");
        await context.State.PutAsync("connections/text", "\"text\"");
        await context.State.PutAsync("connections/empty", "");

        await using var host = await TelegrafHarness.StartAsync(context);

        Assert.Equal(204, (await host.PostAsync("good", "m x=1")).Status);
        Assert.Equal(404, (await host.PostAsync("null", "m x=1")).Status);
    }

    [Fact]
    public async Task A_stored_connection_that_cannot_be_read_is_logged_as_an_error_with_its_key()
    {
        var log = new LevelLogger();
        var context = new FakeAgentContext(Path.GetTempPath()) { Logger = log };
        await context.State.PutAsync("connections/bad", "{ not json");

        await using var host = await TelegrafHarness.StartAsync(context);

        var error = Assert.Single(log.Snapshot(), entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Equal("Could not start Telegraf connection connections/bad", error.Message);
        Assert.IsAssignableFrom<JsonException>(error.Error);
    }

    [Fact]
    public async Task A_runtime_that_cannot_list_the_tags_when_a_connection_is_switched_off_is_logged_and_does_not_fail_the_change()
    {
        var log = new LevelLogger();
        var tags = new FakeAgentTags();
        var context = new FakeAgentContext(Path.GetTempPath(), tags) { Logger = log };
        await using var host = await TelegrafHarness.StartAsync(context);
        var created = await host.CreateAsync("Plant");
        tags.FailListings = 1;

        var off = await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection(null, false, null), default);

        Assert.False(off!.Enabled);
        Assert.True(await UntilAsync(() => log.Snapshot().Any(entry =>
            entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message == $"Could not mark the tags of Telegraf connection {created.Id} bad")));
    }

    [Fact]
    public async Task A_module_started_with_unrelated_state_keys_ignores_them()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await context.State.PutAsync("settings/x", "{ not even json");
        await context.State.PutAsync("connectionsX", "{ not even json");

        await using var host = await TelegrafHarness.StartAsync(context);

        Assert.Empty(await host.Module.ListConnectionsAsync(default));
    }

    // ---- the contract with the gateway's tags ----

    [Fact]
    public async Task A_change_to_the_tags_of_a_connection_that_is_not_running_is_ignored_and_so_is_a_restart_of_its_tags()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var off = await host.CreateAsync("Off", enabled: false);

        await host.Module.BindingsChangedAsync([off.Id, "unknown", ""], default);
        await host.Module.RestartTagsAsync(off.Id, ["tag-a"], default);
        await host.Module.RestartTagsAsync("unknown", [], default);
        await host.Module.BindingsChangedAsync([], default);

        Assert.Equal(0, host.Tags.PublishedCount("tag-a"));
    }

    [Fact]
    public async Task A_restart_of_a_tag_gives_it_the_last_value_again_but_not_the_tags_that_were_not_named()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        var a = host.Tags.AddSeries("a", "m", "", "x", created.Id);
        var b = host.Tags.AddSeries("b", "m", "", "x", created.Id);
        await host.Module.BindingsChangedAsync([created.Id], default);
        await host.PostAsync(created.Id, "m x=1");
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(a) == 1 && host.Tags.PublishedCount(b) == 1));

        await host.Module.RestartTagsAsync(created.Id, [a], default);

        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(a) == 2));
        await Task.Delay(50);
        Assert.Equal(1, host.Tags.PublishedCount(b));
    }

    [Fact]
    public async Task The_tags_of_a_connection_are_listed_with_the_name_the_last_part_of_the_path_and_whether_they_are_on()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        var other = await host.CreateAsync("Other");
        var temperature = host.Tags.AddSeries("Plant.Boiler.Temp", "m", "k=v", "x", created.Id);
        var off = host.Tags.AddSeries("Flat", "m", "", "y", created.Id, enabled: false);
        host.Tags.AddSeries("Elsewhere.Tag", "m", "", "z", other.Id);

        var linked = (await host.Module.ListLinkedTagsAsync(created.Id, default)).OrderBy(tag => tag.Path, StringComparer.Ordinal).ToList();

        Assert.Equal(["Flat", "Plant.Boiler.Temp"], linked.Select(tag => tag.Path));
        Assert.Equal(["Flat", "Temp"], linked.Select(tag => tag.Name));
        Assert.Equal([off, temperature], linked.Select(tag => tag.TagId));
        Assert.Equal([false, true], linked.Select(tag => tag.Enabled));
        Assert.Equal("k=v", linked[1].Binding.GetProperty("tags").GetString());
        Assert.Empty(await host.Module.ListLinkedTagsAsync("unknown", default));
    }

    // ---- test, state, browse and discover ----

    [Fact]
    public async Task The_test_says_how_long_ago_data_came_and_counts_the_series_with_a_thousands_separator()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant");
        await host.PostAsync(created.Id, string.Concat(Enumerable.Range(0, 1234).Select(i => $"m{i} x=1\n")));

        var now = await host.Module.TestConnectionAsync(created.Id, default);
        host.Time.Advance(TimeSpan.FromMilliseconds(999));
        var almost = await host.Module.TestConnectionAsync(created.Id, default);
        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        var second = await host.Module.TestConnectionAsync(created.Id, default);

        Assert.Equal("Data arrived less than a second ago. 1,234 series seen.", now.Message);
        Assert.Equal(now.Message, almost.Message);
        Assert.Equal("Data arrived 1 s ago. 1,234 series seen.", second.Message);
        Assert.All(new[] { now, almost, second }, result => { Assert.True(result.Success); Assert.Equal("ok", result.Status); });
    }

    [Fact]
    public async Task The_test_of_a_connection_that_went_quiet_gives_the_reason_the_tags_carry()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync("Plant", staleAfterSeconds: 10);
        await host.PostAsync(created.Id, "m x=1");
        host.Time.Advance(TimeSpan.FromSeconds(10));

        var result = await host.Module.TestConnectionAsync(created.Id, default);

        Assert.False(result.Success);
        Assert.Equal("stale", result.Status);
        Assert.Equal("No data from the agent for 10 s", result.Message);
        Assert.Null(result.LatencyMs);
    }

    [Fact]
    public async Task The_state_of_every_saved_connection_is_listed_with_the_path_an_agent_posts_to()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var on = await host.CreateAsync("On");
        var off = await host.CreateAsync("Off", enabled: false);

        var states = (await host.Module.GetConnectionStatesAsync(default)).ToDictionary(state => state.Id);

        Assert.Equal(2, states.Count);
        Assert.Equal($"/api/v1/modules/{TelegrafModule.ModuleId}/ingest/{on.Id}", states[on.Id].Address);
        Assert.Equal($"/api/v1/modules/{TelegrafModule.ModuleId}/ingest/{off.Id}", states[off.Id].Address);
        Assert.True(states[on.Id].Enabled);
        Assert.False(states[on.Id].Connected);
        Assert.NotNull(states[on.Id].Details);
        Assert.False(states[off.Id].Enabled);
        Assert.Null(states[off.Id].Details);
        Assert.Null(states[off.Id].Error);
    }

    [Fact]
    public async Task A_measurement_with_a_space_a_bar_and_a_backslash_in_its_name_is_browsed_and_proposed_like_any_other()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        // The measurement is "a |b\c", the tag "k=1" is "v,1" and the field is "f 1".
        await host.PostAsync(created.Id, "a\\ |b\\c,k\\=1=v\\,1 f\\ 1=1i");

        var root = await host.BrowseAsync(created.Id);
        var tagSets = await host.BrowseAsync(created.Id, root.Items[0].Id);
        var fields = await host.BrowseAsync(created.Id, tagSets.Items[0].Id);
        var proposals = await host.DiscoverAsync(created.Id, "T", fields.Items[0].Id);

        Assert.Equal("a |b\\c", root.Items[0].Label);
        Assert.Equal("k=1=v,1", tagSets.Items[0].Label);
        Assert.Equal("f 1   1", fields.Items[0].Label);
        Assert.Equal("a |b\\c", fields.Items[0].Binding.GetProperty("measurement").GetString());
        Assert.Equal("k\\=1=v\\,1", fields.Items[0].Binding.GetProperty("tags").GetString());
        Assert.Equal("T.a__b_c.v_1.f_1", Assert.Single(proposals).SuggestedPath);
    }

    [Fact]
    public async Task Browse_of_a_step_that_is_not_in_the_catalog_is_empty_and_not_an_error()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, "m,k=v x=1");

        Assert.Empty((await host.BrowseAsync(created.Id, BrowseIds.Join("gone"))).Items);
        Assert.Empty((await host.BrowseAsync(created.Id, BrowseIds.Join("m", "k=other"))).Items);
        Assert.Empty((await host.BrowseAsync(created.Id, BrowseIds.Join("m", ""))).Items);
        Assert.Equal("ok", (await host.BrowseAsync(created.Id, BrowseIds.Join("gone"))).Status);
        Assert.Equal("error", (await host.BrowseAsync(created.Id, BrowseIds.Join("m", "k=v", "x", "deeper"))).Status);
    }

    [Fact]
    public async Task A_long_text_value_is_shortened_in_the_label_and_the_metadata_of_a_field_and_its_type_is_string()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, $"m s=\"{new string('s', 300)}\"");

        var field = Assert.Single((await host.BrowseAsync(created.Id, BrowseIds.Join("m", ""))).Items);

        Assert.Equal("s   " + new string('s', FieldValue.MaxShownText) + "...", field.Label);
        Assert.Equal(new string('s', FieldValue.MaxShownText) + "...", field.Metadata!["value"]);
        Assert.Equal("string", field.Metadata["type"]);
        Assert.Equal(12, field.DataType);
    }

    [Fact]
    public async Task The_measurements_and_the_tag_sets_say_how_many_series_they_hold_and_when_one_was_last_seen()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, "m,k=a x=1,y=2");
        host.Time.Advance(TimeSpan.FromMinutes(1));
        await host.PostAsync(created.Id, "m,k=b x=1");

        var root = Assert.Single((await host.BrowseAsync(created.Id)).Items);
        var sets = (await host.BrowseAsync(created.Id, root.Id)).Items;

        Assert.Equal("3", root.Metadata!["series"]);
        Assert.Equal(TelegrafHarness.Start.AddMinutes(1).ToString("O"), root.Metadata["lastSeen"]);
        Assert.Equal(["2", "1"], sets.Select(item => item.Metadata!["series"]));
        Assert.Equal([TelegrafHarness.Start.ToString("O"), TelegrafHarness.Start.AddMinutes(1).ToString("O")], sets.Select(item => item.Metadata!["lastSeen"]));
        Assert.All(sets, item => Assert.Equal("folder", item.Kind));
        Assert.Equal("measurement", root.Binding.EnumerateObject().Single().Name);
    }

    [Fact]
    public async Task Discover_is_refused_for_a_connection_that_is_switched_off_and_is_empty_for_nothing_ticked()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var on = await host.CreateAsync("On");
        var off = await host.CreateAsync("Off", enabled: false);

        Assert.Contains("switched off", (await Assert.ThrowsAsync<ArgumentException>(() => host.DiscoverAsync(off.Id, "T", BrowseIds.Join("m")))).Message);
        Assert.Empty(await host.DiscoverAsync(on.Id, "T"));
    }

    [Fact]
    public async Task A_source_id_with_tags_written_another_way_still_finds_its_series_and_a_bad_one_says_what_is_wrong()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, "m,b=2,a=1 x=1");

        var proposals = await host.DiscoverAsync(created.Id, "T", BrowseIds.Join("m", " b = 2 , a = 1 ", "x"), BrowseIds.Join("m", "a=1,b=2"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => host.DiscoverAsync(created.Id, "T", BrowseIds.Join("m", "a", "x")));

        Assert.Equal(["T.m.1_2.x"], proposals.Select(proposal => proposal.SuggestedPath));
        Assert.Equal("a=1,b=2", proposals[0].Binding.GetProperty("tags").GetString());
        Assert.Contains("'a' has no value", error.Message);
    }

    [Fact]
    public async Task A_target_path_that_is_blank_is_no_target_and_one_that_is_given_is_the_start_of_every_path()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, "m x=1");
        var source = BrowseIds.Join("m", "", "x");

        Assert.Equal("m.x", Assert.Single(await host.Module.DiscoverAsync(created.Id, new DriverDiscoverRequest([source], "   "), default)).SuggestedPath);
        Assert.Equal("m.x", Assert.Single(await host.Module.DiscoverAsync(created.Id, new DriverDiscoverRequest([source], ""), default)).SuggestedPath);
        Assert.Equal("A.B.m.x", Assert.Single(await host.Module.DiscoverAsync(created.Id, new DriverDiscoverRequest([source], "A.B"), default)).SuggestedPath);
    }

    [Fact]
    public async Task A_proposal_made_from_a_series_has_the_data_type_of_what_the_agent_sent_and_a_binding_the_link_follows()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.CreateAsync();
        await host.PostAsync(created.Id, "m f=1.5,i=1i,u=1u,b=t,s=\"x\"");

        var proposals = await host.DiscoverAsync(created.Id, "T", BrowseIds.Join("m"));

        Assert.Equal(["b", "f", "i", "s", "u"], proposals.Select(proposal => proposal.Binding.GetProperty("field").GetString()));
        Assert.Equal(new int?[] { 1, 11, 8, 12, 9 }, proposals.Select(proposal => proposal.DataType));
        Assert.All(proposals, proposal => Assert.Equal("external", proposal.Kind));
        foreach (var proposal in proposals)
        {
            var (binding, error) = TelegrafBinding.Parse(proposal.Binding);
            Assert.Null(error);
            Assert.Equal(new SeriesId("m", "", proposal.Binding.GetProperty("field").GetString()!), binding!.Series);
        }
    }
}
