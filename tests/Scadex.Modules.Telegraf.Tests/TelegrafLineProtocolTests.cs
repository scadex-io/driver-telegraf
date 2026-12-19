using System.Text;
using Scadex.Modules.Telegraf;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>InfluxDB line protocol as Telegraf and other writers send it, and as people mistype it. No gateway needed.</summary>
public sealed class TelegrafLineProtocolTests
{
    private static readonly DateTimeOffset Epoch1700 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    private static TelegrafPoint One(string text, TimePrecision precision = TimePrecision.Nanoseconds)
    {
        var parsed = LineProtocol.Parse(text, precision);
        Assert.True(parsed.ErrorCount == 0, parsed.FirstError);
        return Assert.Single(parsed.Points);
    }

    private static string Error(string text, TimePrecision precision = TimePrecision.Nanoseconds)
    {
        var parsed = LineProtocol.Parse(text, precision);
        Assert.Empty(parsed.Points);
        return Assert.Single(parsed.Errors).Message;
    }

    private static FieldValue Field(TelegrafPoint point, string name) => point.Fields.Single(field => field.Key == name).Value;

    [Fact]
    public void A_line_from_Telegraf_has_its_measurement_tags_fields_and_time()
    {
        var point = One("mem,host=h active=5757820928i,used_percent=38.6,ok=true 1700000000000000000");

        Assert.Equal("mem", point.Measurement);
        Assert.Equal([new KeyValuePair<string, string>("host", "h")], point.Tags);
        Assert.Equal("host=h", point.TagText);
        Assert.Equal(3, point.Fields.Count);
        Assert.Equal(FieldValue.Integer(5757820928), Field(point, "active"));
        Assert.Equal(FieldValue.Float(38.6), Field(point, "used_percent"));
        Assert.Equal(FieldValue.Boolean(true), Field(point, "ok"));
        Assert.Equal(Epoch1700, point.Timestamp);
    }

    [Fact]
    public void Tags_are_sorted_so_the_series_is_the_same_whatever_order_they_come_in()
    {
        var a = One("cpu,host=h,cpu=cpu0 usage=1");
        var b = One("cpu,cpu=cpu0,host=h usage=1");

        Assert.Equal("cpu=cpu0,host=h", a.TagText);
        Assert.Equal(a.TagText, b.TagText);
    }

    [Fact]
    public void A_line_with_no_tags_and_no_time_is_fine()
    {
        var point = One("up value=1");

        Assert.Empty(point.Tags);
        Assert.Equal("", point.TagText);
        Assert.Null(point.Timestamp);
    }

    [Theory]
    [InlineData("5i", "Integer")]
    [InlineData("-5i", "Integer")]
    [InlineData("5u", "Unsigned")]
    [InlineData("5", "Float")]
    [InlineData("5.", "Float")]
    [InlineData(".5", "Float")]
    [InlineData("-1.5e-3", "Float")]
    [InlineData("1E10", "Float")]
    [InlineData("+3", "Float")]
    [InlineData("\"text\"", "Text")]
    [InlineData("t", "Boolean")]
    [InlineData("T", "Boolean")]
    [InlineData("true", "Boolean")]
    [InlineData("True", "Boolean")]
    [InlineData("TRUE", "Boolean")]
    [InlineData("f", "Boolean")]
    [InlineData("F", "Boolean")]
    [InlineData("false", "Boolean")]
    [InlineData("False", "Boolean")]
    [InlineData("FALSE", "Boolean")]
    public void Every_kind_of_value_is_told_by_how_it_is_written(string written, string kind)
    {
        Assert.Equal(Enum.Parse<FieldKind>(kind), Field(One($"m x={written}"), "x").Kind);
    }

    [Fact]
    public void The_extremes_of_each_number_type_are_kept_exactly()
    {
        var point = One($"m a={long.MaxValue}i,b={long.MinValue}i,c={ulong.MaxValue}u,d=1.7976931348623157e308");

        Assert.Equal(long.MaxValue, Field(point, "a").AsLong);
        Assert.Equal(long.MinValue, Field(point, "b").AsLong);
        Assert.Equal(ulong.MaxValue, Field(point, "c").AsUnsigned);
        Assert.Equal(double.MaxValue, Field(point, "d").AsDouble);
    }

    [Theory]
    [InlineData("9223372036854775808i")]
    [InlineData("-1u")]
    [InlineData("18446744073709551616u")]
    [InlineData("1e999")]
    [InlineData("NaN")]
    [InlineData("Inf")]
    [InlineData("Infinity")]
    [InlineData("0x10")]
    [InlineData("abc")]
    [InlineData("tru")]
    [InlineData("5ii")]
    [InlineData("1.5i")]
    [InlineData("--5")]
    [InlineData("i")]
    public void A_value_that_is_not_one_the_protocol_has_is_refused(string written)
    {
        var parsed = LineProtocol.Parse($"m x={written}");

        Assert.Empty(parsed.Points);
        Assert.Contains("Field 'x'", Assert.Single(parsed.Errors).Message);
    }

    [Fact]
    public void A_string_has_its_quotes_and_backslashes_escaped_and_nothing_else()
    {
        var point = One("m s=\"say \\\"hi\\\" \\\\ at C:\\temp, then=go\",n=1");

        Assert.Equal("say \"hi\" \\ at C:\\temp, then=go", Field(point, "s").Text);
        Assert.Equal(1.0, Field(point, "n").AsDouble);
    }

    [Fact]
    public void A_string_may_run_over_several_lines_and_the_line_after_it_still_counts_from_the_right_number()
    {
        var parsed = LineProtocol.Parse("a s=\"one\ntwo\r\nthree\"\nb x=oops\nc x=1");

        Assert.Equal(2, parsed.Points.Count);
        Assert.Equal("one\ntwo\r\nthree", parsed.Points[0].Fields[0].Value.Text);
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(4, error.Line);
    }

    [Fact]
    public void Names_and_tags_can_hold_commas_equals_signs_and_spaces_when_escaped()
    {
        var point = One("my\\ meas\\,ured,ho\\ st=a\\,b\\=c\\ d,k=v disk\\ free=1");

        Assert.Equal("my meas,ured", point.Measurement);
        Assert.Equal("ho st", point.Tags[0].Key);
        Assert.Equal("a,b=c d", point.Tags[0].Value);
        Assert.Equal("disk free", point.Fields[0].Key);
    }

    [Fact]
    public void A_backslash_before_anything_else_is_a_backslash()
    {
        var point = One("path\\x,dir=C:\\Windows v\\n=1");

        Assert.Equal("path\\x", point.Measurement);
        Assert.Equal("C:\\Windows", point.Tags[0].Value);
        Assert.Equal("v\\n", point.Fields[0].Key);
    }

    [Fact]
    public void A_tag_value_may_hold_an_equals_sign_without_an_escape()
    {
        Assert.Equal("a=b", One("m,k=a=b x=1").Tags[0].Value);
    }

    [Fact]
    public void A_duplicate_tag_keeps_the_last_value_and_a_duplicate_field_arrives_in_order_so_the_last_wins()
    {
        var point = One("m,k=1,k=2 x=1,x=2");

        Assert.Equal("k=2", point.TagText);
        Assert.Equal([1.0, 2.0], point.Fields.Select(field => field.Value.AsDouble));
    }

    [Theory]
    [InlineData("Nanoseconds", "1700000000000000000")]
    [InlineData("Microseconds", "1700000000000000")]
    [InlineData("Milliseconds", "1700000000000")]
    [InlineData("Seconds", "1700000000")]
    public void The_precision_says_what_a_timestamp_counts(string precision, string stamp)
    {
        Assert.Equal(Epoch1700, One($"m x=1 {stamp}", Enum.Parse<TimePrecision>(precision)).Timestamp);
    }

    [Fact]
    public void A_fractional_second_survives_to_the_tick()
    {
        var point = One("m x=1 1700000000123456789");

        Assert.Equal(Epoch1700.AddTicks(1_234_567), point.Timestamp);
    }

    [Fact]
    public void A_time_before_1970_is_a_time()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(-1), One("m x=1 -1000000000").Timestamp);
    }

    [Theory]
    [InlineData("m x=1 abc", "is not a timestamp")]
    [InlineData("m x=1 1.5", "is not a timestamp")]
    [InlineData("m x=1 1700000000000000000 extra", "after the timestamp")]
    public void A_timestamp_that_is_not_one_is_refused_with_the_reason(string line, string reason)
    {
        Assert.Contains(reason, Error(line));
    }

    [Fact]
    public void A_timestamp_far_outside_the_dates_that_can_be_kept_is_refused_whatever_the_precision()
    {
        Assert.Contains("outside the years", Error("m x=1 99999999999999", TimePrecision.Seconds));
    }

    [Fact]
    public void Comments_blank_lines_crlf_and_a_byte_order_mark_are_all_skipped_or_read()
    {
        var parsed = LineProtocol.Parse("\uFEFF# a comment\r\n\r\n   \r\na x=1\r\n  # another\r\n\tb,k=v y=2i 1700000000000000000\r\n");

        Assert.Equal(0, parsed.ErrorCount);
        Assert.Equal(["a", "b"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal(Epoch1700, parsed.Points[1].Timestamp);
    }

    [Fact]
    public void A_body_with_no_final_line_break_still_has_its_last_line()
    {
        Assert.Equal(2, LineProtocol.Parse("a x=1\nb x=2").Points.Count);
    }

    [Fact]
    public void Extra_spaces_between_the_parts_are_allowed()
    {
        var point = One("m,k=v   x=1,y=2    1700000000000000000   ");

        Assert.Equal(2, point.Fields.Count);
        Assert.Equal(Epoch1700, point.Timestamp);
    }

    [Theory]
    [InlineData("m", "no fields")]
    [InlineData("m,k=v", "no fields")]
    [InlineData("m ", "no fields")]
    [InlineData(" ,k=v x=1", "no name")]
    [InlineData("m,k x=1", "Tag 'k' has no value")]
    [InlineData("m,k= x=1", "Tag 'k' has no value")]
    [InlineData("m,=v x=1", "has no name")]
    [InlineData("m,k=v,, x=1", "has no name")]
    [InlineData("m x", "Field 'x' has no value")]
    [InlineData("m x=", "no value")]
    [InlineData("m =1", "has no name")]
    [InlineData("m x=1,", "has no name")]
    [InlineData("m x=\"open", "never ends")]
    [InlineData("m x=\"a\"b", "after its text")]
    public void A_line_that_is_not_line_protocol_says_what_is_wrong(string line, string expected)
    {
        Assert.Contains(expected, Error(line), StringComparison.Ordinal);
    }

    [Fact]
    public void A_bad_line_costs_only_that_line_and_is_numbered()
    {
        var parsed = LineProtocol.Parse("good x=1\n# comment\n\nbad\nalso,k=good y=2i\nworse x=1 notatime\nlast z=true");

        Assert.Equal(["good", "also", "last"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal([4, 6], parsed.Errors.Select(error => error.Line));
        Assert.Equal(2, parsed.ErrorCount);
        Assert.StartsWith("line 4: ", parsed.FirstError);
    }

    [Fact]
    public void A_name_that_is_too_long_is_refused_and_not_kept()
    {
        var long512 = new string('a', LineProtocol.MaxNameLength);
        var tooLong = new string('a', LineProtocol.MaxNameLength + 1);

        Assert.Equal(long512, One($"{long512} x=1").Measurement);
        Assert.Contains("longer than", Error($"{tooLong} x=1"));
        Assert.Contains("longer than", Error($"m,k={tooLong} x=1"));
        Assert.Contains("longer than", Error($"m {tooLong}=1"));
    }

    [Fact]
    public void A_body_of_garbage_keeps_a_few_errors_and_counts_the_rest()
    {
        var parsed = LineProtocol.Parse(string.Concat(Enumerable.Repeat("garbage\n", 5000)));

        Assert.Empty(parsed.Points);
        Assert.Equal(5000, parsed.ErrorCount);
        Assert.Equal(ParseResult.MaxKeptErrors, parsed.Errors.Count);
        Assert.Equal(1, parsed.Errors[0].Line);
    }

    [Fact]
    public void An_unclosed_quote_costs_the_line_it_is_on_and_the_lines_after_it_are_read_again()
    {
        // The string on line 1 never ends, so it runs to the end of the body, and that is a fault of line 1 only.
        var parsed = LineProtocol.Parse("a s=\"open\nb x=1\nc x=2");

        Assert.Equal(["b", "c"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal(1, Assert.Single(parsed.Errors).Line);
    }

    [Fact]
    public void A_body_of_a_few_megabytes_is_read_quickly()
    {
        var body = new StringBuilder();
        for (var i = 0; i < 40_000; i++) body.Append("cpu,host=h").Append(i % 50).Append(",cpu=cpu").Append(i % 8).Append(" usage_idle=").Append(i).Append(".5,usage_user=1i,ok=true 1700000000000000000\n");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var parsed = LineProtocol.Parse(body.ToString());

        Assert.Equal(40_000, parsed.Points.Count);
        Assert.Equal(0, parsed.ErrorCount);
        // A guard against a parser that slows down with the size of the body, not a benchmark: a loaded machine and a debug build are slow.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"it took {watch.Elapsed}");
    }

    /// <summary>
    /// Whatever bytes come in, the parser answers with points and faults and never throws, never loops, and every point it did
    /// read has what a point must have.
    /// </summary>
    [Fact]
    public void Random_damage_to_good_lines_never_throws_and_never_yields_a_point_without_fields()
    {
        var good = new[]
        {
            "mem,host=h active=5757820928i,used_percent=38.6 1700000000000000000",
            "m\\ x,k\\=1=a\\,b s=\"q\\\"uote\\\\\",b=true,u=7u",
            "cpu,cpu=cpu0,host=h usage_idle=99.1,usage_user=0.9 1700000000",
            "up value=1",
        };
        var alphabet = "\\\",= \t\r\n#iutfTF0123456789.-+eE\"abc\0\uFEFF\u00e9";
        var random = new Random(20261115);
        for (var round = 0; round < 3000; round++)
        {
            var text = new StringBuilder(good[random.Next(good.Length)] + "\n" + good[random.Next(good.Length)]);
            for (var edits = random.Next(1, 6); edits > 0; edits--)
            {
                var at = random.Next(text.Length + 1);
                var edit = random.Next(3);
                if (edit == 0 || at >= text.Length) text.Insert(at, alphabet[random.Next(alphabet.Length)]);
                else if (edit == 1) text.Remove(at, 1);
                else text[at] = alphabet[random.Next(alphabet.Length)];
            }

            var parsed = LineProtocol.Parse(text.ToString(), (TimePrecision)random.Next(4));

            foreach (var point in parsed.Points)
            {
                Assert.NotEmpty(point.Measurement);
                Assert.NotEmpty(point.Fields);
                Assert.All(point.Fields, field => Assert.NotEmpty(field.Key));
                Assert.All(point.Tags, tag => Assert.False(tag.Key.Length == 0 || tag.Value.Length == 0));
            }
            Assert.True(parsed.ErrorCount >= parsed.Errors.Count);
        }
    }

    [Fact]
    public void Random_text_never_throws()
    {
        var random = new Random(7);
        var alphabet = "\\\",= \t\r\n#iutfTF0123456789.-+eE\"ab";
        for (var round = 0; round < 3000; round++)
        {
            var text = new string(Enumerable.Range(0, random.Next(0, 120)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());

            var parsed = LineProtocol.Parse(text);

            Assert.True(parsed.Points.Count + parsed.ErrorCount <= text.Length + 1);
        }
    }

    [Fact]
    public void The_precision_words_are_the_ones_the_write_api_has()
    {
        Assert.True(TimePrecisions.TryParse(null, out var none));
        Assert.Equal(TimePrecision.Nanoseconds, none);
        Assert.True(TimePrecisions.TryParse("ns", out _));
        Assert.True(TimePrecisions.TryParse("us", out var us));
        Assert.Equal(TimePrecision.Microseconds, us);
        Assert.True(TimePrecisions.TryParse("ms", out var ms));
        Assert.Equal(TimePrecision.Milliseconds, ms);
        Assert.True(TimePrecisions.TryParse("s", out var s));
        Assert.Equal(TimePrecision.Seconds, s);
        Assert.False(TimePrecisions.TryParse("h", out _));
        Assert.False(TimePrecisions.TryParse("NS", out _));
    }

    [Fact]
    public void A_field_is_a_value_for_the_runtime_of_the_kind_it_was_sent_as()
    {
        Assert.Equal(ScadexValueKind.Double, FieldValue.Float(1.5).ToValue().Kind);
        Assert.Equal(ScadexValueKind.Int64, FieldValue.Integer(-3).ToValue().Kind);
        Assert.Equal(ScadexValueKind.UInt64, FieldValue.Unsigned(3).ToValue().Kind);
        Assert.Equal(ScadexValueKind.Boolean, FieldValue.Boolean(false).ToValue().Kind);
        Assert.Equal("hi", FieldValue.String("hi").ToValue().Value);
        Assert.Equal(["float", "integer", "unsigned", "boolean", "string"], Enum.GetValues<FieldKind>().Select(kind => kind.Wire()));
        Assert.Equal([11, 8, 9, 1, 12], Enum.GetValues<FieldKind>().Select(kind => kind.TagDataType()));
    }
}
