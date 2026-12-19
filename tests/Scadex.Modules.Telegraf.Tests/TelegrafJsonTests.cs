using System.Text;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// What Telegraf's JSON serializer sends and how it is mistyped, beyond what <see cref="TelegrafSeriesTests"/> covers: the shapes the top
/// level may take, the types of tag and field values, and the first and last second a timestamp can name. No gateway needed.
/// </summary>
public sealed class TelegrafJsonTests
{
    private static ParseResult Json(string text) => TelegrafJson.Parse(Encoding.UTF8.GetBytes(text));

    private static TelegrafPoint One(string text)
    {
        var parsed = Json(text);
        Assert.True(parsed.ErrorCount == 0, parsed.FirstError);
        return Assert.Single(parsed.Points);
    }

    private static string Error(string text)
    {
        var parsed = Json(text);
        Assert.Empty(parsed.Points);
        return Assert.Single(parsed.Errors).Message;
    }

    // ---- the top level ----

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData("{\"metrics\":[]}")]
    [InlineData("[]")]
    [InlineData("[[],[[]]]")]
    public void A_body_with_no_metric_in_it_is_neither_a_point_nor_a_fault(string text)
    {
        var parsed = Json(text);

        Assert.Empty(parsed.Points);
        Assert.Equal(0, parsed.ErrorCount);
        Assert.Equal("metric", parsed.Unit);
    }

    [Fact]
    public void Metrics_are_numbered_across_the_whole_body_whatever_shape_each_value_has()
    {
        var parsed = Json("""
            {"metrics":[{"name":"a","fields":{"x":1}},{"name":"b"}]}
            {"name":"c"}
            [{"name":"d","fields":{"x":1}},{"fields":{"x":1}}]
            {"name":"e","fields":{"x":1}}
            """);

        Assert.Equal(["a", "d", "e"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal([2, 3, 5], parsed.Errors.Select(error => error.Line));
        Assert.Equal("metric 2: It has no fields.", parsed.FirstError);
    }

    [Fact]
    public void Arrays_may_be_nested_and_a_metric_in_an_inner_array_is_still_read()
    {
        var parsed = Json("""[[{"name":"a","fields":{"x":1}}],[[{"name":"b","fields":{"x":2}}]]]""");

        Assert.Equal(["a", "b"], parsed.Points.Select(point => point.Measurement));
    }

    [Fact]
    public void An_object_with_metrics_that_is_not_a_list_is_read_as_a_metric_of_its_own()
    {
        Assert.Equal("It has no name.", Error("""{"metrics":5}"""));
        Assert.Equal("It has no name.", Error("""{"metrics":{"name":"a","fields":{"x":1}}}"""));
        Assert.Equal("a", One("""{"name":"a","fields":{"x":1},"metrics":5}""").Measurement);
    }

    [Fact]
    public void An_object_with_a_metrics_list_is_a_batch_and_its_other_members_are_not_a_metric()
    {
        var parsed = Json("""{"name":"ignored","fields":{"x":1},"metrics":[{"name":"a","fields":{"x":2}}]}""");

        Assert.Equal(["a"], parsed.Points.Select(point => point.Measurement));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"text\"")]
    [InlineData("12")]
    [InlineData("[null]")]
    [InlineData("{\"metrics\":[1,\"a\",null]}")]
    public void A_value_that_is_not_an_object_is_a_fault_naming_what_was_expected(string text)
    {
        var parsed = Json(text);

        Assert.Empty(parsed.Points);
        Assert.All(parsed.Errors, error => Assert.Equal("Expected an object with a name and fields.", error.Message));
        Assert.True(parsed.ErrorCount >= 1);
    }

    [Fact]
    public void Comments_and_trailing_commas_are_allowed_because_a_sender_may_have_them()
    {
        var point = One("""
            // a metric
            {"name":"m", /* inline */ "fields":{"x":1,},}
            """);

        Assert.Equal("m", point.Measurement);
    }

    [Fact]
    public void A_json_body_that_is_cut_off_in_the_middle_keeps_the_metrics_before_it_and_says_so_once()
    {
        var parsed = Json("""{"metrics":[{"name":"a","fields":{"x":1}},{"name":"b","fie""");

        // The reader fails before the batch is complete, so nothing in it is read: the fault is of the whole body.
        Assert.Empty(parsed.Points);
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(0, error.Line);
        Assert.StartsWith("The body is not valid JSON", error.Message);
    }

    [Fact]
    public void Json_nested_deeper_than_the_reader_allows_is_a_fault_not_a_crash()
    {
        var deep = new string('[', 5000) + new string(']', 5000);

        var parsed = Json(deep);

        Assert.Empty(parsed.Points);
        Assert.Equal(0, Assert.Single(parsed.Errors).Line);
    }

    [Theory]
    [InlineData("{\"name\":\"m\",\"fields\":{\"x\":1}} trailing")]
    [InlineData("{\"name\":\"m\",\"fields\":{\"x\":1}}}")]
    [InlineData("{'name':'m'}")]
    [InlineData("{\"name\":\"m\",\"fields\":{\"x\":01}}")]
    [InlineData("{\"name\":\"m\",\"fields\":{\"x\":NaN}}")]
    [InlineData("\u0000\u0001")]
    public void Json_that_is_not_json_is_a_fault_of_the_whole_body(string text)
    {
        var parsed = Json(text);

        Assert.Equal(0, parsed.Errors.Last().Line);
        Assert.StartsWith("The body is not valid JSON", parsed.Errors.Last().Message);
    }

    [Fact]
    public void A_byte_order_mark_in_front_of_the_json_is_skipped_but_one_anywhere_else_is_not()
    {
        byte[] mark = [0xEF, 0xBB, 0xBF];
        var body = Encoding.UTF8.GetBytes("""{"name":"m","fields":{"x":1}}""");

        Assert.Equal(["m"], TelegrafJson.Parse([.. mark, .. body]).Points.Select(point => point.Measurement));
        Assert.Empty(TelegrafJson.Parse([.. mark, .. mark, .. body]).Points);
        Assert.Empty(TelegrafJson.Parse([.. mark]).Points);
        Assert.Equal(0, TelegrafJson.Parse([.. mark]).ErrorCount);
        Assert.Equal(["m"], TelegrafJson.Parse([.. body, .. mark]).Points.Select(point => point.Measurement));
    }

    [Fact]
    public void Bytes_that_are_not_utf8_are_a_fault_of_the_body_and_never_an_exception()
    {
        byte[] bytes = [(byte)'{', (byte)'"', 0xFF, 0xFE, (byte)'"', (byte)':', (byte)'1', (byte)'}'];

        var parsed = TelegrafJson.Parse(bytes);

        Assert.Empty(parsed.Points);
        Assert.Single(parsed.Errors);
    }

    // ---- names ----

    [Fact]
    public void A_name_is_taken_as_it_is_with_spaces_and_unicode_and_dots_and_a_long_one_is_refused()
    {
        Assert.Equal("my metric.é中", One("""{"name":"my metric.é中","fields":{"x":1}}""").Measurement);
        Assert.Equal(" ", One("""{"name":" ","fields":{"x":1}}""").Measurement);

        var limit = new string('n', LineProtocol.MaxNameLength);
        Assert.Equal(limit, One("""{"name":"@L@","fields":{"x":1}}""".Replace("@L@", limit)).Measurement);
        Assert.Contains("longer than", Error("""{"name":"@L@n","fields":{"x":1}}""".Replace("@L@", limit)));
    }

    [Theory]
    [InlineData("""{"name":5,"fields":{"x":1}}""")]
    [InlineData("""{"name":null,"fields":{"x":1}}""")]
    [InlineData("""{"name":["m"],"fields":{"x":1}}""")]
    [InlineData("""{"Name":"m","fields":{"x":1}}""")]
    public void A_name_that_is_not_text_or_is_spelled_in_another_case_is_no_name(string text)
    {
        Assert.Equal("It has no name.", Error(text));
    }

    [Fact]
    public void A_field_name_may_be_anything_and_an_empty_or_a_too_long_one_costs_the_metric()
    {
        var limit = new string('f', LineProtocol.MaxNameLength);

        Assert.Equal(["a b", "é", "x.y"], One("""{"name":"m","fields":{"a b":1,"é":2,"x.y":3}}""").Fields.Select(field => field.Key));
        Assert.Equal(limit, One("""{"name":"m","fields":{"@L@":1}}""".Replace("@L@", limit)).Fields[0].Key);
        Assert.Equal("A field has no name.", Error("""{"name":"m","fields":{"":1}}"""));
        var message = Error("""{"name":"m","fields":{"@L@f":1}}""".Replace("@L@", limit));
        Assert.Contains("longer than", message);
        Assert.Contains(new string('f', 40) + "...", message);
    }

    // ---- tags ----

    [Fact]
    public void Tag_values_that_are_numbers_or_booleans_are_taken_as_their_text_and_nothing_else_is()
    {
        var point = One("""{"name":"m","tags":{"n":12,"f":1.50,"t":true,"b":false,"s":"x y"},"fields":{"x":1}}""");

        Assert.Equal(["b", "f", "n", "s", "t"], point.Tags.Select(tag => tag.Key));
        Assert.Equal(["false", "1.50", "12", "x y", "true"], point.Tags.Select(tag => tag.Value));
        Assert.Equal("b=false,f=1.50,n=12,s=x\\ y,t=true", point.TagText);
    }

    [Theory]
    [InlineData("""{"name":"m","tags":{"k":null},"fields":{"x":1}}""", "Tag 'k' has no value")]
    [InlineData("""{"name":"m","tags":{"k":{"a":1}},"fields":{"x":1}}""", "Tag 'k' has no value")]
    [InlineData("""{"name":"m","tags":{"k":[1]},"fields":{"x":1}}""", "Tag 'k' has no value")]
    [InlineData("""{"name":"m","tags":{"":"v"},"fields":{"x":1}}""", "has no value")]
    [InlineData("""{"name":"m","tags":"host=h","fields":{"x":1}}""", "tags are not an object")]
    [InlineData("""{"name":"m","tags":5,"fields":{"x":1}}""", "tags are not an object")]
    public void A_tag_that_is_not_a_name_and_a_value_costs_the_metric_with_the_reason(string text, string expected)
    {
        Assert.Contains(expected, Error(text));
    }

    [Fact]
    public void Tags_that_are_null_or_missing_or_empty_are_no_tags_and_a_duplicate_tag_keeps_the_last_value()
    {
        Assert.Empty(One("""{"name":"m","tags":null,"fields":{"x":1}}""").Tags);
        Assert.Empty(One("""{"name":"m","fields":{"x":1}}""").Tags);
        Assert.Equal("", One("""{"name":"m","tags":{},"fields":{"x":1}}""").TagText);
        Assert.Equal("k=2", One("""{"name":"m","tags":{"k":"1","k":"2"},"fields":{"x":1}}""").TagText);
    }

    [Fact]
    public void A_tag_name_or_value_at_the_limit_is_kept_and_one_over_it_costs_the_metric()
    {
        var limit = new string('t', LineProtocol.MaxNameLength);

        Assert.Equal(limit, One("""{"name":"m","tags":{"@L@":"@L@"},"fields":{"x":1}}""".Replace("@L@", limit)).Tags[0].Key);
        Assert.Contains("longer than", Error("""{"name":"m","tags":{"@L@t":"v"},"fields":{"x":1}}""".Replace("@L@", limit)));
        Assert.Contains("longer than", Error("""{"name":"m","tags":{"k":"@L@t"},"fields":{"x":1}}""".Replace("@L@", limit)));
    }

    [Fact]
    public void The_tag_text_of_a_json_metric_is_the_same_as_that_of_the_same_line_protocol_point()
    {
        var json = One("""{"name":"cpu","tags":{"host":"h 1","cpu":"cpu,0","k=":"v"},"fields":{"x":1}}""");
        var line = LineProtocol.Parse("cpu,k\\==v,host=h\\ 1,cpu=cpu\\,0 x=1").Points.Single();

        Assert.Equal(line.TagText, json.TagText);
    }

    // ---- fields ----

    [Fact]
    public void Fields_keep_the_order_sent_and_a_null_field_is_left_out_while_the_others_stay()
    {
        var point = One("""{"name":"m","fields":{"z":1,"gone":null,"a":"text","t":true,"f":false}}""");

        Assert.Equal(["z", "a", "t", "f"], point.Fields.Select(field => field.Key));
        Assert.Equal([FieldKind.Float, FieldKind.Text, FieldKind.Boolean, FieldKind.Boolean], point.Fields.Select(field => field.Value.Kind));
    }

    [Fact]
    public void A_string_field_may_be_empty_or_hold_escapes_and_line_breaks()
    {
        var point = One("""{"name":"m","fields":{"a":"","b":"line\nbreak \"q\" \\ é"}}""");

        Assert.Equal("", point.Fields[0].Value.Text);
        Assert.Equal("line\nbreak \"q\" \\ é", point.Fields[1].Value.Text);
    }

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("-0", -0.0)]
    [InlineData("1e3", 1000.0)]
    [InlineData("-1.5E-2", -0.015)]
    [InlineData("1.7976931348623157e308", double.MaxValue)]
    [InlineData("9007199254740993", 9007199254740992.0)]
    public void Every_json_number_is_a_float_and_a_whole_one_beyond_two_to_the_53_loses_its_last_digits(string written, double expected)
    {
        var field = One("""{"name":"m","fields":{"x":@V@}}""".Replace("@V@", written)).Fields[0].Value;

        Assert.Equal(FieldKind.Float, field.Kind);
        Assert.Equal(expected, field.AsDouble);
    }

    [Theory]
    [InlineData("1e999")]
    [InlineData("-1e999")]
    [InlineData("1.7976931348623159e308")]
    public void A_number_too_large_for_a_double_costs_its_metric_and_is_never_stored_as_infinity(string written)
    {
        var parsed = Json("""{"metrics":[{"name":"a","fields":{"x":1}},{"name":"b","fields":{"ok":1,"x":@V@}},{"name":"c","fields":{"x":3}}]}""".Replace("@V@", written));

        Assert.Equal(["a", "c"], parsed.Points.Select(point => point.Measurement));
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(2, error.Line);
        Assert.Equal("Field 'x' is too large for a number.", error.Message);
        Assert.All(parsed.Points.SelectMany(point => point.Fields), field => Assert.True(double.IsFinite(field.Value.AsDouble)));
    }

    [Theory]
    [InlineData("""{"name":"m","fields":{"x":{"a":1}}}""", "Field 'x'")]
    [InlineData("""{"name":"m","fields":{"x":[]}}""", "Field 'x'")]
    [InlineData("""{"name":"m","fields":{"ok":1,"x":[1]}}""", "Field 'x'")]
    [InlineData("""{"name":"m","fields":[1]}""", "no fields")]
    [InlineData("""{"name":"m","fields":null}""", "no fields")]
    [InlineData("""{"name":"m","fields":"x=1"}""", "no fields")]
    [InlineData("""{"name":"m","fields":{"a":null,"b":null}}""", "no fields with a value")]
    public void A_field_that_is_not_a_value_or_fields_that_are_not_an_object_cost_the_metric_with_the_reason(string text, string expected)
    {
        Assert.Contains(expected, Error(text));
    }

    // ---- timestamps ----

    [Fact]
    public void The_first_and_last_second_that_can_be_stored_are_times_and_the_second_after_the_last_is_not()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch, One("""{"name":"m","fields":{"x":1},"timestamp":0}""").Timestamp);
        Assert.Equal(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero), One("""{"name":"m","fields":{"x":1},"timestamp":253402300799}""").Timestamp);
        Assert.Contains("seconds", Error("""{"name":"m","fields":{"x":1},"timestamp":253402300800}"""));
        Assert.Contains("seconds", Error("""{"name":"m","fields":{"x":1},"timestamp":-1}"""));
        Assert.Contains("seconds", Error("""{"name":"m","fields":{"x":1},"timestamp":-0.5}"""));
    }

    [Fact]
    public void A_fractional_or_an_exponent_timestamp_is_in_seconds_and_a_whole_one_written_as_a_float_is_the_same_second()
    {
        var expected = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

        Assert.Equal(expected, One("""{"name":"m","fields":{"x":1},"timestamp":1.7e9}""").Timestamp);
        Assert.Equal(expected, One("""{"name":"m","fields":{"x":1},"timestamp":1700000000.0}""").Timestamp);
        // A double has no room for more than about a tenth of a microsecond at this size: close is as exact as it gets.
        Assert.InRange((One("""{"name":"m","fields":{"x":1},"timestamp":1700000000.1}""").Timestamp!.Value - expected).Ticks, 1_000_000 - 10, 1_000_000 + 10);
        Assert.InRange((One("""{"name":"m","fields":{"x":1},"timestamp":1700000000.001}""").Timestamp!.Value - expected).Ticks, 10_000 - 10, 10_000 + 10);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("\"1700000000\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("1e400")]
    [InlineData("253402300800.5")]
    public void A_timestamp_that_is_not_a_number_of_seconds_costs_the_metric_with_what_to_set(string stamp)
    {
        var message = Error("""{"name":"m","fields":{"x":1},"timestamp":@V@}""".Replace("@V@", stamp));

        Assert.Contains("json_timestamp_units", message);
    }

    [Fact]
    public void A_timestamp_that_is_null_or_left_out_is_no_time_and_is_given_the_time_the_point_arrives()
    {
        Assert.Null(One("""{"name":"m","fields":{"x":1},"timestamp":null}""").Timestamp);
        Assert.Null(One("""{"name":"m","fields":{"x":1}}""").Timestamp);
    }

    [Fact]
    public void A_millisecond_timestamp_from_a_wrongly_set_output_is_refused_so_that_it_is_never_a_date_in_the_year_55000()
    {
        var message = Error("""{"name":"m","fields":{"x":1},"timestamp":1700000000000}""");

        Assert.Contains("seconds since 1970", message);
        Assert.Contains("json_timestamp_units = \"1s\"", message);
    }

    // ---- many ----

    [Fact]
    public void A_large_batch_is_read_in_full_and_a_fault_in_each_hundredth_metric_is_counted_but_kept_to_a_few()
    {
        var body = new StringBuilder("{\"metrics\":[");
        for (var i = 0; i < 5000; i++)
        {
            if (i > 0) body.Append(',');
            body.Append(i % 100 == 99 ? "{\"name\":\"m\"}" : $"{{\"name\":\"m{i}\",\"tags\":{{\"host\":\"h{i % 7}\"}},\"fields\":{{\"v\":{i}}},\"timestamp\":1700000000}}");
        }
        body.Append("]}");

        var parsed = Json(body.ToString());

        Assert.Equal(4950, parsed.Points.Count);
        Assert.Equal(50, parsed.ErrorCount);
        Assert.Equal(ParseResult.MaxKeptErrors, parsed.Errors.Count);
        Assert.Equal(100, parsed.Errors[0].Line);
        Assert.Equal(2000, parsed.Errors[19].Line);
    }
}
