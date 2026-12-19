using System.Text;
using System.Text.Json;
using Scadex.Modules.Telegraf;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Telegraf.Tests.TelegrafTestHelpers;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>Telegraf's JSON, the catalog of series that have been seen, tag sets, and the binding that follows one series.</summary>
public sealed class TelegrafSeriesTests
{
    private static ParseResult Json(string text) => TelegrafJson.Parse(Encoding.UTF8.GetBytes(text));

    // ---- Telegraf JSON ----

    [Fact]
    public void A_batch_from_the_http_output_is_read_in_seconds()
    {
        var parsed = Json("""{"metrics":[{"name":"mem","tags":{"host":"h"},"fields":{"used":1,"ok":true,"label":"x"},"timestamp":1700000000},{"name":"cpu","tags":{},"fields":{"idle":99.5}}]}""");

        Assert.Equal(0, parsed.ErrorCount);
        Assert.Equal(2, parsed.Points.Count);
        var mem = parsed.Points[0];
        Assert.Equal("mem", mem.Measurement);
        Assert.Equal("host=h", mem.TagText);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), mem.Timestamp);
        Assert.Equal(FieldKind.Boolean, mem.Fields.Single(field => field.Key == "ok").Value.Kind);
        Assert.Equal("x", mem.Fields.Single(field => field.Key == "label").Value.Text);
        Assert.Null(parsed.Points[1].Timestamp);
    }

    [Fact]
    public void Every_number_in_json_is_a_float_because_json_cannot_tell_five_from_five_point_zero()
    {
        var parsed = Json("""{"name":"m","fields":{"a":5,"b":5.0,"c":5.5,"d":9007199254740993}}""");

        Assert.All(parsed.Points[0].Fields, field => Assert.Equal(FieldKind.Float, field.Value.Kind));
    }

    [Fact]
    public void A_single_metric_and_several_one_after_another_are_read()
    {
        var parsed = Json("{\"name\":\"a\",\"fields\":{\"x\":1}}\n{\"name\":\"b\",\"fields\":{\"x\":2}}\n");

        Assert.Equal(["a", "b"], parsed.Points.Select(point => point.Measurement));
    }

    [Fact]
    public void A_list_of_metrics_at_the_top_is_read()
    {
        var parsed = Json("""[{"name":"a","fields":{"x":1}},{"name":"b","fields":{"x":2}}]""");

        Assert.Equal(2, parsed.Points.Count);
    }

    [Theory]
    [InlineData("""{"name":"m","fields":{"x":1},"timestamp":1700000000000}""")]
    [InlineData("""{"name":"m","fields":{"x":1},"timestamp":1700000000000000000}""")]
    [InlineData("""{"name":"m","fields":{"x":1},"timestamp":-1}""")]
    [InlineData("""{"name":"m","fields":{"x":1},"timestamp":"1700000000"}""")]
    public void A_timestamp_that_is_not_in_seconds_is_refused_not_taken_for_a_far_away_date(string body)
    {
        var parsed = Json(body);

        Assert.Empty(parsed.Points);
        Assert.Contains("seconds", Assert.Single(parsed.Errors).Message);
    }

    [Fact]
    public void A_fractional_second_is_kept()
    {
        var parsed = Json("""{"name":"m","fields":{"x":1},"timestamp":1700000000.25}""");

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).AddMilliseconds(250), parsed.Points[0].Timestamp);
    }

    [Theory]
    [InlineData("""{"fields":{"x":1}}""", "no name")]
    [InlineData("""{"name":"","fields":{"x":1}}""", "no name")]
    [InlineData("""{"name":"m"}""", "no fields")]
    [InlineData("""{"name":"m","fields":{}}""", "no fields with a value")]
    [InlineData("""{"name":"m","fields":{"x":null}}""", "no fields with a value")]
    [InlineData("""{"name":"m","fields":{"x":[1]}}""", "Field 'x'")]
    [InlineData("""{"name":"m","fields":{"x":{"y":1}}}""", "Field 'x'")]
    [InlineData("""{"name":"m","tags":{"k":""},"fields":{"x":1}}""", "Tag 'k' has no value")]
    [InlineData("""{"name":"m","tags":[1],"fields":{"x":1}}""", "tags are not an object")]
    [InlineData("""[1]""", "Expected an object")]
    [InlineData("""5""", "Expected an object")]
    public void A_metric_that_is_not_one_says_what_is_wrong(string body, string expected)
    {
        var parsed = Json(body);

        Assert.Empty(parsed.Points);
        Assert.Contains(expected, Assert.Single(parsed.Errors).Message);
    }

    [Fact]
    public void A_bad_metric_costs_only_itself_and_is_numbered_from_one()
    {
        var parsed = Json("""{"metrics":[{"name":"a","fields":{"x":1}},{"name":"b"},{"name":"c","fields":{"x":3}}]}""");

        Assert.Equal(["a", "c"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal(2, Assert.Single(parsed.Errors).Line);
        Assert.StartsWith("metric 2: ", parsed.FirstError);
    }

    [Fact]
    public void Broken_json_keeps_what_came_before_it_and_is_a_fault_of_the_whole_body()
    {
        var parsed = Json("{\"name\":\"a\",\"fields\":{\"x\":1}}\n{\"name\":");

        Assert.Equal(["a"], parsed.Points.Select(point => point.Measurement));
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(0, error.Line);
        Assert.StartsWith("The body is not valid JSON", parsed.Describe(error));
    }

    [Fact]
    public void Random_damage_to_json_never_throws()
    {
        var good = """{"metrics":[{"name":"mem","tags":{"host":"h"},"fields":{"used":1,"s":"x"},"timestamp":1700000000}]}""";
        var random = new Random(11);
        for (var round = 0; round < 2000; round++)
        {
            var bytes = Encoding.UTF8.GetBytes(good);
            for (var edits = random.Next(1, 5); edits > 0; edits--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);

            var parsed = TelegrafJson.Parse(bytes);

            Assert.All(parsed.Points, point => Assert.NotEmpty(point.Fields));
        }
    }

    // ---- tag sets ----

    [Fact]
    public void A_tag_set_has_one_spelling_whatever_order_it_is_written_in()
    {
        Assert.True(TagSets.TryParse("host=h,cpu=cpu0", out var a, out _));
        Assert.True(TagSets.TryParse("cpu=cpu0, host = h", out var b, out _));

        Assert.Equal("cpu=cpu0,host=h", TagSets.Canonical(a));
        Assert.Equal(TagSets.Canonical(a), TagSets.Canonical(b));
    }

    [Fact]
    public void A_tag_set_with_awkward_characters_reads_back_as_it_was_written()
    {
        KeyValuePair<string, string>[] tags = [new("a b", "x,y=z"), new("back\\slash", " lead and trail ")];

        var text = TagSets.Canonical(tags);
        Assert.True(TagSets.TryParse(text, out var back, out var error), error);

        Assert.Equal(tags, back);
    }

    [Theory]
    [InlineData("host", "has no value")]
    [InlineData("host=", "has no value")]
    [InlineData("=h", "no name")]
    [InlineData("host=a,host=b", "given twice")]
    public void A_tag_set_that_is_not_one_says_what_is_wrong(string text, string expected)
    {
        Assert.False(TagSets.TryParse(text, out _, out var error));
        Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host=h,")]
    public void An_empty_tag_set_or_a_comma_too_many_is_fine(string? text)
    {
        Assert.True(TagSets.TryParse(text, out var tags, out _));
        Assert.True(tags.Length <= 1);
    }

    // ---- the catalog ----

    private static TelegrafPoint Point(string measurement, string host, string field = "v", double value = 1) =>
        Points($"{measurement},host={host} {field}={value}")[0];

    [Fact]
    public void The_catalog_keeps_the_last_value_of_each_series_and_when_it_was_seen()
    {
        var catalog = new SeriesCatalog();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

        catalog.Observe(Points("cpu,host=h idle=90.5,ok=true")[0], t0, t0);
        catalog.Observe(Points("cpu,host=h idle=91.5")[0], t0.AddSeconds(10), t0.AddSeconds(10));

        Assert.Equal(2, catalog.Count);
        Assert.True(catalog.TryGet(new SeriesId("cpu", "host=h", "idle"), out var idle));
        Assert.Equal(91.5, idle.Last.AsDouble);
        Assert.Equal(FieldKind.Float, idle.Kind);
        Assert.Equal(2, idle.Points);
        Assert.Equal(t0.AddSeconds(10), idle.LastSeen);
        Assert.True(catalog.TryGet(new SeriesId("cpu", "host=h", "ok"), out var ok));
        Assert.Equal(FieldKind.Boolean, ok.Kind);
        Assert.False(catalog.TryGet(new SeriesId("cpu", "host=other", "idle"), out _));
    }

    [Fact]
    public void An_older_point_does_not_replace_the_last_value_but_is_still_a_sighting()
    {
        var catalog = new SeriesCatalog();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_100);

        catalog.Observe(Points("m x=2")[0], now, now);
        catalog.Observe(Points("m x=1")[0], now.AddSeconds(-50), now.AddSeconds(5));

        Assert.True(catalog.TryGet(new SeriesId("m", "", "x"), out var entry));
        Assert.Equal(2, entry.Last.AsDouble);
        Assert.Equal(now, entry.PointTime);
        Assert.Equal(now.AddSeconds(5), entry.LastSeen);
    }

    [Fact]
    public void A_full_catalog_forgets_the_series_seen_least_recently()
    {
        var catalog = new SeriesCatalog(capacity: 3);
        var now = DateTimeOffset.UtcNow;
        catalog.Observe(Point("m", "a"), now, now);
        catalog.Observe(Point("m", "b"), now, now);
        catalog.Observe(Point("m", "c"), now, now);
        // a is seen again, so b is the oldest.
        catalog.Observe(Point("m", "a"), now, now);

        catalog.Observe(Point("m", "d"), now, now);

        Assert.Equal(3, catalog.Count);
        Assert.Equal(1, catalog.Evicted);
        Assert.False(catalog.TryGet(new SeriesId("m", "host=b", "v"), out _));
        Assert.True(catalog.TryGet(new SeriesId("m", "host=a", "v"), out _));
        Assert.True(catalog.TryGet(new SeriesId("m", "host=c", "v"), out _));
        Assert.True(catalog.TryGet(new SeriesId("m", "host=d", "v"), out _));
    }

    [Fact]
    public void An_agent_that_makes_up_names_cannot_grow_the_catalog_past_its_limit()
    {
        var catalog = new SeriesCatalog();
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < SeriesCatalog.DefaultCapacity * 3; i++) catalog.Observe(Point("m", $"h{i}"), now, now);

        Assert.Equal(SeriesCatalog.DefaultCapacity, catalog.Count);
        Assert.Equal(SeriesCatalog.DefaultCapacity * 2, catalog.Evicted);
        Assert.Equal(SeriesCatalog.DefaultCapacity, catalog.List().Count);
    }

    [Fact]
    public void The_listing_is_ordered_by_measurement_then_tags_then_field()
    {
        var catalog = new SeriesCatalog();
        var now = DateTimeOffset.UtcNow;
        foreach (var text in new[] { "b,host=z f=1", "a,host=z g=1,f=1", "a,host=y f=1" }) catalog.Observe(Points(text)[0], now, now);

        Assert.Equal(["a|host=y|f", "a|host=z|f", "a|host=z|g", "b|host=z|f"], catalog.List().Select(entry => entry.Id.Key));
    }

    [Fact]
    public async Task The_catalog_stands_up_to_many_writers_and_readers_at_once()
    {
        var catalog = new SeriesCatalog(capacity: 500);
        var now = DateTimeOffset.UtcNow;
        var writers = Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
        {
            for (var i = 0; i < 4000; i++) catalog.Observe(Point("m", $"w{writer}h{i % 700}"), now, now);
        }));
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++) _ = catalog.List();
        });

        await Task.WhenAll(writers.Append(reader));

        Assert.Equal(500, catalog.Count);
        Assert.Equal(500, catalog.List().Count);
    }

    // ---- the binding ----

    private static (TelegrafBinding? Binding, string? Error) Parse(object document) =>
        TelegrafBinding.Parse(JsonSerializer.SerializeToElement(document));

    [Fact]
    public void A_binding_names_a_series_and_matches_it_whatever_order_the_tags_are_in()
    {
        var (binding, error) = Parse(new { measurement = "cpu", tags = "host=h, cpu=cpu0", field = "usage_idle" });

        Assert.Null(error);
        Assert.Equal(new SeriesId("cpu", "cpu=cpu0,host=h", "usage_idle"), binding!.Series);
        var point = Points("cpu,host=h,cpu=cpu0 usage_idle=1")[0];
        Assert.Equal(binding.Series, new SeriesId(point.Measurement, point.TagText, "usage_idle"));
    }

    [Fact]
    public void A_binding_without_tags_matches_only_a_series_without_any()
    {
        var (binding, _) = Parse(new { measurement = "up", field = "value" });

        Assert.Equal(new SeriesId("up", "", "value"), binding!.Series);
        Assert.NotEqual(binding.Series, new SeriesId("up", "host=h", "value"));
    }

    [Fact]
    public void Tags_can_be_given_as_an_object_too()
    {
        var (binding, error) = Parse(new { measurement = "m", tags = new { host = "h", n = 3 }, field = "f" });

        Assert.Null(error);
        Assert.Equal("host=h,n=3", binding!.Tags);
    }

    [Fact]
    public void A_binding_is_written_back_the_way_it_was_proposed()
    {
        var (binding, _) = Parse(new { measurement = "cpu", tags = "host=h", field = "usage" });

        var document = JsonSerializer.SerializeToElement(binding!.ToDocument());
        var (again, _) = TelegrafBinding.Parse(document);

        Assert.Equal(binding, again);
        Assert.False(JsonSerializer.SerializeToElement(new TelegrafBinding("up", "", "v").ToDocument()).TryGetProperty("tags", out _));
    }

    [Theory]
    [InlineData("""{"field":"f"}""", "measurement")]
    [InlineData("""{"measurement":"m"}""", "field")]
    [InlineData("""{"measurement":" ","field":"f"}""", "measurement")]
    [InlineData("""{"measurement":"m","field":"f","tags":"host"}""", "has no value")]
    [InlineData("""{"measurement":"m","field":"f","tags":"a=1,a=2"}""", "given twice")]
    [InlineData("""{"measurement":"m","field":"f","tags":{"a":""}}""", "has no value")]
    [InlineData("""[]""", "which series")]
    public void A_binding_that_is_not_one_says_what_the_tag_needs(string document, string expected)
    {
        var (binding, error) = TelegrafBinding.Parse(JsonDocument.Parse(document).RootElement);

        Assert.Null(binding);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Browse_ids_survive_bars_and_backslashes_in_names()
    {
        var id = BrowseIds.Join("a|b", "path=C:\\x|y", "f\\");

        Assert.Equal(["a|b", "path=C:\\x|y", "f\\"], BrowseIds.Split(id));
        Assert.Equal(["only"], BrowseIds.Split(BrowseIds.Join("only")));
    }

    [Fact]
    public void A_name_becomes_one_path_segment()
    {
        Assert.Equal("usage_idle", TelegrafModule.Segment("usage.idle"));
        Assert.Equal("C__Program_Files_x", TelegrafModule.Segment("C:\\Program Files/x"));
        Assert.Equal("_", TelegrafModule.Segment(""));
        Assert.Equal("m-1_é", TelegrafModule.Segment("m-1_é"));
        Assert.Equal("_a_", TelegrafModule.Segment("[a]"));
    }
}
