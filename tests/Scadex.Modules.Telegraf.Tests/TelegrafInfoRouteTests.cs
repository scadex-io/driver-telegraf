using System.Text.Json;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>The read-only routes of the module (status, series, setup), called through the handlers it mapped, with a clock the tests move. No gateway needed.</summary>
public sealed class TelegrafInfoRouteTests
{
    private const string SeriesRoute = "/connections/{id}/series";
    private const string SetupRoute = "/connections/{id}/setup";

    private static Task<TelegrafHarness.Answer> Series(TelegrafHarness host, string id, string? measurement = null, int? limit = null) =>
        host.CallAsync("GET", SeriesRoute, id, measurement, limit, CancellationToken.None);

    private static Task<TelegrafHarness.Answer> Setup(TelegrafHarness host, string id) =>
        host.CallAsync("GET", SetupRoute, id, CancellationToken.None);

    // ---- status ----

    [Fact]
    public void A_module_that_has_not_started_says_it_is_not_running_and_has_no_connections()
    {
        var routes = new RecordingRoutes();
        var module = new TelegrafModule();
        module.MapEndpoints(routes);

        var status = JsonSerializer.SerializeToElement(routes.Find("GET", "/status")!.Handler.DynamicInvoke(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("io.scadex.driver.telegraf", status.GetProperty("moduleId").GetString());
        Assert.False(status.GetProperty("running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("startedAt").ValueKind);
        Assert.Equal(0, status.GetProperty("connections").GetArrayLength());
    }

    [Fact]
    public async Task The_status_of_a_running_module_has_its_start_and_each_connection_with_its_counters()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Plant", staleAfterSeconds: 30);
        host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);
        host.Time.Advance(TimeSpan.FromSeconds(5));
        await host.PostAsync(connection.Id, "m x=1\nbroken\nn y=\"s\"");

        var status = (await host.CallAsync("GET", "/status")).Body;

        Assert.True(status.GetProperty("running").GetBoolean());
        Assert.Equal(TelegrafHarness.Start, status.GetProperty("startedAt").GetDateTimeOffset());
        var entry = Assert.Single(status.GetProperty("connections").EnumerateArray());
        Assert.Equal(connection.Id, entry.GetProperty("id").GetString());
        Assert.True(entry.GetProperty("connected").GetBoolean());
        Assert.Equal("receiving", entry.GetProperty("state").GetString());
        Assert.Equal(TelegrafHarness.Start.AddSeconds(5), entry.GetProperty("stateChangedAt").GetDateTimeOffset());
        Assert.Equal(1, entry.GetProperty("tagCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("error").ValueKind);
        Assert.Equal(2, entry.GetProperty("seriesCount").GetInt32());
        Assert.Equal(2, entry.GetProperty("pointsReceived").GetInt32());
        Assert.Equal(1, entry.GetProperty("rejectedLines").GetInt32());
        Assert.Equal(0, entry.GetProperty("droppedSamples").GetInt32());
        Assert.Equal(0, entry.GetProperty("outOfOrder").GetInt32());
        Assert.Equal(0, entry.GetProperty("futureClamped").GetInt32());
        Assert.Equal(TelegrafHarness.Start.AddSeconds(5), entry.GetProperty("lastReceived").GetDateTimeOffset());
    }

    [Fact]
    public async Task The_status_of_a_connection_that_went_quiet_says_stale_with_the_reason_and_one_that_never_heard_says_waiting()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var quiet = await host.CreateAsync("Quiet", staleAfterSeconds: 30);
        var never = await host.CreateAsync("Never", staleAfterSeconds: 0);
        await host.PostAsync(quiet.Id, "m x=1");

        host.Time.Advance(TimeSpan.FromSeconds(31));
        var status = (await host.CallAsync("GET", "/status")).Body.GetProperty("connections").EnumerateArray().ToDictionary(entry => entry.GetProperty("id").GetString()!);

        Assert.Equal("stale", status[quiet.Id].GetProperty("state").GetString());
        Assert.False(status[quiet.Id].GetProperty("connected").GetBoolean());
        Assert.Equal("No data from the agent for 30 s", status[quiet.Id].GetProperty("error").GetString());
        Assert.Equal("waiting", status[never.Id].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status[never.Id].GetProperty("lastReceived").ValueKind);
    }

    [Fact]
    public async Task A_switched_off_connection_is_not_in_the_status_and_a_stopped_module_says_it_is_not_running()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var on = await host.CreateAsync("On");
        await host.CreateAsync("Off", enabled: false);

        var running = (await host.CallAsync("GET", "/status")).Body;
        await host.Module.StopAsync(default);
        var stopped = (await host.CallAsync("GET", "/status")).Body;

        Assert.Equal([on.Id], running.GetProperty("connections").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()));
        Assert.False(stopped.GetProperty("running").GetBoolean());
        Assert.Equal(0, stopped.GetProperty("connections").GetArrayLength());
    }

    // ---- series ----

    [Fact]
    public async Task The_series_of_a_connection_that_does_not_exist_is_answered_404()
    {
        await using var host = await TelegrafHarness.StartAsync();

        var answer = await Series(host, "nothing");

        Assert.Equal(404, answer.Status);
        Assert.Equal("not found", answer.Body.GetProperty("code").GetString());
        Assert.Equal("Connection not found.", answer.Body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_series_of_a_connection_that_is_switched_off_is_an_empty_list_with_the_default_capacity()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var off = await host.CreateAsync("Off", enabled: false);

        var answer = await Series(host, off.Id);

        Assert.Equal(200, answer.Status);
        Assert.Equal(5000, answer.Body.GetProperty("capacity").GetInt32());
        Assert.Equal(0, answer.Body.GetProperty("count").GetInt32());
        Assert.Equal(0, answer.Body.GetProperty("evicted").GetInt32());
        Assert.Equal(0, answer.Body.GetProperty("series").GetArrayLength());
    }

    [Fact]
    public async Task A_series_is_listed_with_its_tags_type_last_value_and_the_times_it_was_measured_and_seen()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        host.Time.Advance(TimeSpan.FromSeconds(10));
        await host.PostAsync(connection.Id, "cpu,host=h\\ 1,cpu=cpu0 idle=97.5 1700000000000000000");
        host.Time.Advance(TimeSpan.FromSeconds(10));
        await host.PostAsync(connection.Id, "cpu,cpu=cpu0,host=h\\ 1 idle=98.5 1700000001000000000");

        var answer = await Series(host, connection.Id);

        var series = Assert.Single(answer.Body.GetProperty("series").EnumerateArray());
        Assert.Equal("cpu", series.GetProperty("measurement").GetString());
        Assert.Equal("idle", series.GetProperty("field").GetString());
        Assert.Equal("float", series.GetProperty("type").GetString());
        Assert.Equal(98.5, series.GetProperty("value").GetDouble());
        Assert.Equal(2, series.GetProperty("points").GetInt32());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_001), series.GetProperty("measured").GetDateTimeOffset());
        Assert.Equal(TelegrafHarness.Start.AddSeconds(20), series.GetProperty("lastSeen").GetDateTimeOffset());
        var tags = series.GetProperty("tags");
        Assert.Equal(["cpu", "host"], tags.EnumerateObject().Select(tag => tag.Name));
        Assert.Equal("h 1", tags.GetProperty("host").GetString());
    }

    [Fact]
    public async Task The_value_of_a_series_is_a_json_value_of_its_own_kind_and_a_long_text_is_cut()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var text = new string('t', 1000);
        await host.PostAsync(connection.Id, $"m f=1.5,i=-7i,u=18446744073709551615u,b=false,s=\"hi\",long=\"{text}\"");

        var answer = await Series(host, connection.Id);

        var series = answer.Body.GetProperty("series").EnumerateArray().ToDictionary(entry => entry.GetProperty("field").GetString()!);
        Assert.Equal(1.5, series["f"].GetProperty("value").GetDouble());
        Assert.Equal(-7L, series["i"].GetProperty("value").GetInt64());
        Assert.Equal(ulong.MaxValue, series["u"].GetProperty("value").GetUInt64());
        Assert.Equal(JsonValueKind.False, series["b"].GetProperty("value").ValueKind);
        Assert.Equal("hi", series["s"].GetProperty("value").GetString());
        Assert.Equal(new string('t', FieldValue.MaxShownText) + "...", series["long"].GetProperty("value").GetString());
        Assert.Equal(["float", "integer", "unsigned", "boolean", "string", "string"], new[] { "f", "i", "u", "b", "s", "long" }.Select(field => series[field].GetProperty("type").GetString()));
    }

    [Fact]
    public async Task The_series_can_be_narrowed_to_one_measurement_by_its_exact_name()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "cpu a=1,b=2\nCPU a=1\ncpu2 a=1\nmem a=1");

        Assert.Equal(["cpu", "cpu"], (await Series(host, connection.Id, "cpu")).Body.GetProperty("series").EnumerateArray().Select(entry => entry.GetProperty("measurement").GetString()));
        Assert.Equal(1, (await Series(host, connection.Id, "CPU")).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(0, (await Series(host, connection.Id, "nothing")).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(5, (await Series(host, connection.Id, "")).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(5, (await Series(host, connection.Id, null)).Body.GetProperty("series").GetArrayLength());
        // The count is of the catalog, not of what was listed.
        Assert.Equal(5, (await Series(host, connection.Id, "nothing")).Body.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task The_listing_is_cut_to_the_limit_which_is_one_thousand_unless_asked_and_never_less_than_one_or_more_than_the_catalog_holds()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        // 5200 series arrive: the catalog holds 5000 of them and says how many it let go.
        await host.PostAsync(connection.Id, string.Concat(Enumerable.Range(0, 5200).Select(i => $"m{i:D5} v=1\n")));

        var normal = (await Series(host, connection.Id)).Body;

        Assert.Equal(5000, normal.GetProperty("count").GetInt32());
        Assert.Equal(5000, normal.GetProperty("capacity").GetInt32());
        Assert.Equal(200, normal.GetProperty("evicted").GetInt32());
        Assert.Equal(1000, normal.GetProperty("series").GetArrayLength());
        Assert.Equal(5000, (await Series(host, connection.Id, limit: 100_000)).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(5000, (await Series(host, connection.Id, limit: int.MaxValue)).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(1, (await Series(host, connection.Id, limit: 0)).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(1, (await Series(host, connection.Id, limit: -5)).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(1, (await Series(host, connection.Id, limit: int.MinValue)).Body.GetProperty("series").GetArrayLength());
        Assert.Equal(7, (await Series(host, connection.Id, limit: 7)).Body.GetProperty("series").GetArrayLength());
    }

    [Fact]
    public async Task The_listing_that_is_cut_keeps_the_order_of_the_catalog_so_a_page_is_the_first_of_it()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "c v=1\nb v=1\na v=1");

        var answer = await Series(host, connection.Id, limit: 2);

        Assert.Equal(["a", "b"], answer.Body.GetProperty("series").EnumerateArray().Select(entry => entry.GetProperty("measurement").GetString()));
    }

    [Fact]
    public async Task A_catalog_is_empty_after_the_module_is_started_again_because_what_an_agent_sent_is_not_stored()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        string id;
        await using (var first = await TelegrafHarness.StartAsync(context))
        {
            id = (await first.CreateAsync()).Id;
            await first.PostAsync(id, "m x=1");
            Assert.Equal(1, (await Series(first, id)).Body.GetProperty("count").GetInt32());
        }

        await using var second = await TelegrafHarness.StartAsync(context);

        var answer = await Series(second, id);
        Assert.Equal(200, answer.Status);
        Assert.Equal(0, answer.Body.GetProperty("count").GetInt32());
        Assert.Equal(204, (await second.PostAsync(id, "m x=2")).Status);
    }

    // ---- setup ----

    [Fact]
    public async Task The_setup_of_a_connection_that_does_not_exist_is_answered_404()
    {
        await using var host = await TelegrafHarness.StartAsync();

        var answer = await Setup(host, "nothing");

        Assert.Equal(404, answer.Status);
        Assert.Equal("not found", answer.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_setup_is_a_toml_for_the_connection_with_the_origin_left_for_the_dashboard_to_fill_in()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Boiler room");

        var answer = await Setup(host, connection.Id);

        Assert.Equal(200, answer.Status);
        Assert.Equal("toml", answer.Body.GetProperty("language").GetString());
        Assert.Equal("telegraf.conf for Boiler room", answer.Body.GetProperty("title").GetString());
        var text = answer.Body.GetProperty("text").GetString()!;
        Assert.Contains($"urls = [\"{{origin}}/api/v1/modules/io.scadex.driver.telegraf/ingest/{connection.Id}\"]", text);
        Assert.Equal(3, text.Split("{origin}").Length - 1);
    }

    [Fact]
    public async Task The_setup_of_a_switched_off_connection_is_still_there_to_be_read_and_follows_a_rename()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Boiler room", enabled: false);

        Assert.Equal(200, (await Setup(host, connection.Id)).Status);

        await host.Module.UpdateConnectionAsync(connection.Id, new(Name: "Boiler house", null, null), default);
        Assert.Equal("telegraf.conf for Boiler house", (await Setup(host, connection.Id)).Body.GetProperty("title").GetString());
    }

    [Fact]
    public void The_setup_text_is_the_same_on_every_platform_and_names_the_connection_where_it_says_who_is_sending()
    {
        var config = TelegrafTestHelpers.AgentConfig(name: "Boiler \"A\" é", id: "abc");

        var text = TelegrafModule.SetupText(config);

        Assert.StartsWith("# Telegraf, sending to the gateway as connection \"Boiler \"A\" é\".", text);
        Assert.DoesNotContain("\r", text);
        Assert.Equal(1, text.Split("[[outputs.influxdb_v2]]").Length - 1);
        Assert.Equal(2, text.Split("[[outputs.http]]").Length - 1);
        Assert.Equal(2, text.Split("Authorization = \"Bearer <an API key with the operator role>\"").Length - 1);
        Assert.Equal(1, text.Split("token = \"<an API key with the operator role>\"").Length - 1);
        Assert.Equal(3, text.Split("{origin}/api/v1/modules/io.scadex.driver.telegraf/ingest/abc").Length - 1);
    }

    [Fact]
    public void The_setup_text_gives_the_http_output_the_content_the_module_reads_and_the_json_the_unit_it_expects()
    {
        var text = TelegrafModule.SetupText(TelegrafTestHelpers.AgentConfig());

        Assert.Contains("content_encoding = \"gzip\"", text);
        Assert.Contains("method = \"POST\"", text);
        Assert.Contains("use_batch_format = true", text);
        Assert.Contains("json_timestamp_units = \"1s\"", text);
        Assert.True(text.IndexOf("data_format = \"influx\"", StringComparison.Ordinal) < text.IndexOf("data_format = \"json\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_setup_text_made_for_each_connection_names_its_own_id_and_no_other()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var a = await host.CreateAsync("A");
        var b = await host.CreateAsync("B");

        var textA = (await Setup(host, a.Id)).Body.GetProperty("text").GetString()!;
        var textB = (await Setup(host, b.Id)).Body.GetProperty("text").GetString()!;

        Assert.Contains(a.Id, textA);
        Assert.DoesNotContain(b.Id, textA);
        Assert.Contains(b.Id, textB);
        Assert.DoesNotContain(a.Id, textB);
    }
}
