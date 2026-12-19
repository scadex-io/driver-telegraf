using System.Globalization;
using System.Text;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// The corners of line protocol that <see cref="TelegrafLineProtocolTests"/> leaves out: how every escape is read, where a number stops
/// being one, the first and last instant a timestamp can name, and the way a fault is worded. No gateway needed.
/// </summary>
public sealed class LineProtocolBoundaryTests
{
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

    // ---- nothing in, nothing out ----

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n\r\n")]
    [InlineData("   \t  ")]
    [InlineData("﻿")]
    [InlineData("# one\n# two\n   # three")]
    public void A_body_with_no_line_in_it_is_neither_a_point_nor_a_fault(string text)
    {
        var parsed = LineProtocol.Parse(text);

        Assert.Empty(parsed.Points);
        Assert.Empty(parsed.Errors);
        Assert.Equal(0, parsed.ErrorCount);
        Assert.Null(parsed.FirstError);
    }

    [Fact]
    public void A_fault_is_worded_with_the_unit_and_number_of_the_line_and_a_fault_of_the_whole_body_has_no_number()
    {
        var parsed = LineProtocol.Parse("ok x=1\nbad");

        Assert.Equal("line", parsed.Unit);
        Assert.Equal("line 2: The line has no fields: after the measurement and its tags come a space and the fields.", parsed.FirstError);
        Assert.Equal("The body is broken.", parsed.Describe(new LineError(0, "The body is broken.")));
        Assert.Equal("metric 7: x", new ParseResult { Unit = "metric" }.Describe(new LineError(7, "x")));
    }

    // ---- strings ----

    [Fact]
    public void An_empty_string_is_a_value_and_a_string_may_hold_everything_a_name_may_not()
    {
        var point = One("m a=\"\",b=\"x=1, y=2 # not a comment\",c=\"tab\there\",d=\"é中\U0001F600\"");

        Assert.Equal("", Field(point, "a").Text);
        Assert.Equal("x=1, y=2 # not a comment", Field(point, "b").Text);
        Assert.Equal("tab\there", Field(point, "c").Text);
        Assert.Equal("é中\U0001F600", Field(point, "d").Text);
        Assert.All(point.Fields, field => Assert.Equal(FieldKind.Text, field.Value.Kind));
    }

    [Fact]
    public void A_string_may_end_in_an_escaped_backslash_and_a_lone_trailing_backslash_ends_the_body_with_a_fault()
    {
        Assert.Equal("a\\", Field(One("m s=\"a\\\\\""), "s").Text);
        Assert.Equal("a\\n", Field(One("m s=\"a\\n\""), "s").Text);
        Assert.Contains("never ends", Error("m s=\"a\\"));
    }

    [Fact]
    public void A_string_may_be_followed_by_a_timestamp_or_another_field_and_by_nothing_else()
    {
        var point = One("m s=\"a b\",n=2i 1700000000000000000");

        Assert.Equal("a b", Field(point, "s").Text);
        Assert.Equal(2, Field(point, "n").AsLong);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), point.Timestamp);
        Assert.Contains("after its text", Error("m s=\"a\"x"));
        Assert.Contains("after its text", Error("m s=\"a\"\"b\""));
    }

    // ---- escapes in names ----

    [Fact]
    public void Every_escape_in_a_field_name_and_a_tag_is_taken_away_and_the_name_reads_back_as_it_was_meant()
    {
        var point = One("m\\,x,t\\,1=a\\ b,t\\=2=c\\=d,t3=e\\,f f\\ 1=1,f\\,2=2,f\\=3=3");

        Assert.Equal("m,x", point.Measurement);
        Assert.Equal(["t,1", "t3", "t=2"], point.Tags.Select(tag => tag.Key));
        Assert.Equal("a b", point.Tags.Single(tag => tag.Key == "t,1").Value);
        Assert.Equal("c=d", point.Tags.Single(tag => tag.Key == "t=2").Value);
        Assert.Equal("e,f", point.Tags.Single(tag => tag.Key == "t3").Value);
        Assert.Equal(["f 1", "f,2", "f=3"], point.Fields.Select(field => field.Key));
    }

    [Fact]
    public void The_tag_text_of_a_point_with_awkward_tags_is_one_a_binding_can_name_it_by()
    {
        var point = One("m,a\\ b=x\\,y,c=d\\=e f=1");

        Assert.Equal("a\\ b=x\\,y,c=d\\=e", point.TagText);
        Assert.True(TagSets.TryParse(point.TagText, out var back, out var error), error);
        Assert.Equal(point.Tags, back);
    }

    [Fact]
    public void A_comma_straight_after_the_measurement_with_no_tag_is_a_tag_with_no_name()
    {
        Assert.Contains("no name", Error("m, x=1"));
        Assert.Contains("no name", Error("m,"));
    }

    // ---- where a number stops being one ----

    [Theory]
    [InlineData("+5i", 5L)]
    [InlineData("-0i", 0L)]
    [InlineData("007i", 7L)]
    [InlineData("9223372036854775807i", long.MaxValue)]
    [InlineData("-9223372036854775808i", long.MinValue)]
    public void An_integer_may_carry_a_sign_and_leading_zeros_and_reaches_the_limits_of_64_bits(string written, long expected)
    {
        var field = Field(One($"m x={written}"), "x");

        Assert.Equal(FieldKind.Integer, field.Kind);
        Assert.Equal(expected, field.AsLong);
    }

    [Theory]
    [InlineData("0u", 0UL)]
    [InlineData("007u", 7UL)]
    [InlineData("18446744073709551615u", ulong.MaxValue)]
    public void An_unsigned_integer_reaches_the_limits_of_64_bits_without_a_sign(string written, ulong expected)
    {
        var field = Field(One($"m x={written}"), "x");

        Assert.Equal(FieldKind.Unsigned, field.Kind);
        Assert.Equal(expected, field.AsUnsigned);
    }

    [Theory]
    [InlineData("+5u")]
    [InlineData("1_000")]
    [InlineData("1,5")]
    [InlineData("1-2")]
    [InlineData("1.2.3")]
    [InlineData(".")]
    [InlineData("e5")]
    [InlineData("1e")]
    [InlineData("+")]
    [InlineData("-")]
    [InlineData("0b11")]
    [InlineData("1e5i")]
    [InlineData("1.0u")]
    [InlineData("-i")]
    [InlineData("tT")]
    [InlineData("nan")]
    [InlineData("-Infinity")]
    [InlineData("１２")]
    public void A_token_that_only_looks_like_a_number_is_refused(string written)
    {
        var parsed = LineProtocol.Parse($"m x={written}");

        Assert.Empty(parsed.Points);
        Assert.Contains("Field '", Assert.Single(parsed.Errors).Message);
    }

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("-0", -0.0)]
    [InlineData("1e5", 100000.0)]
    [InlineData("1E+5", 100000.0)]
    [InlineData("1e-2", 0.01)]
    [InlineData("5.", 5.0)]
    [InlineData("-.5", -0.5)]
    [InlineData("4.9e-324", double.Epsilon)]
    [InlineData("2.2250738585072014e-308", 2.2250738585072014e-308)]
    [InlineData("0.1", 0.1)]
    public void A_float_is_read_the_way_the_machine_reads_a_decimal_whatever_the_culture(string written, double expected)
    {
        InOddCulture(() =>
        {
            var field = Field(One($"m x={written}"), "x");

            Assert.Equal(FieldKind.Float, field.Kind);
            Assert.Equal(expected, field.AsDouble);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(field.AsDouble));
        });
    }

    /// <summary>Runs <paramref name="body"/> in a culture with a comma for a decimal point and another minus sign, as a German one has.</summary>
    private static void InOddCulture(Action body)
    {
        var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        odd.NumberFormat.NumberDecimalSeparator = ",";
        odd.NumberFormat.NumberGroupSeparator = ".";
        odd.NumberFormat.NegativeSign = "\u2212";
        odd.NumberFormat.PositiveSign = "plus";
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = odd;
        try { body(); }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("1e308", true)]
    [InlineData("1.7976931348623157e308", true)]
    [InlineData("1.7976931348623159e308", false)]
    [InlineData("1e309", false)]
    [InlineData("-1e309", false)]
    public void A_float_that_does_not_fit_a_double_is_refused_not_stored_as_infinity(string written, bool fits)
    {
        var parsed = LineProtocol.Parse($"m x={written}");

        if (fits) Assert.Single(parsed.Points);
        else Assert.Contains("too large", Assert.Single(parsed.Errors).Message);
    }

    [Fact]
    public void Booleans_are_the_words_the_protocol_has_and_no_others()
    {
        foreach (var word in new[] { "t", "T", "true", "True", "TRUE" }) Assert.True(Field(One($"m x={word}"), "x").AsBool, word);
        foreach (var word in new[] { "f", "F", "false", "False", "FALSE" }) Assert.False(Field(One($"m x={word}"), "x").AsBool, word);
        foreach (var word in new[] { "tRuE", "yes", "no", "on", "1b", "FaLsE", "ttrue" }) Assert.Contains("Field 'x'", Error($"m x={word}"));
    }

    [Fact]
    public void A_long_token_in_a_fault_is_cut_so_that_a_body_of_garbage_does_not_come_back_in_the_answer()
    {
        var message = Error("m x=" + new string('9', 200) + "q");

        Assert.Contains(new string('9', 40) + "...", message);
        Assert.True(message.Length < 200, message);
    }

    // ---- timestamps ----

    [Fact]
    public void The_epoch_and_the_last_tick_of_year_9999_are_times_and_one_past_each_end_is_not()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch, One("m x=1 0").Timestamp);
        Assert.Equal(DateTimeOffset.UnixEpoch, One("m x=1 -0").Timestamp);

        // 9999-12-31 23:59:59 and 0001-01-01 00:00:00, in seconds since 1970.
        const long lastSecond = 253_402_300_799;
        const long firstSecond = -62_135_596_800;
        Assert.Equal(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero), One($"m x=1 {lastSecond}", TimePrecision.Seconds).Timestamp);
        Assert.Contains("outside the years", Error($"m x=1 {lastSecond + 1}", TimePrecision.Seconds));

        Assert.Equal(DateTimeOffset.MinValue, One($"m x=1 {firstSecond}", TimePrecision.Seconds).Timestamp);
        Assert.Contains("outside the years", Error($"m x=1 {firstSecond - 1}", TimePrecision.Seconds));
    }

    [Theory]
    [InlineData("Microseconds")]
    [InlineData("Milliseconds")]
    [InlineData("Seconds")]
    public void A_timestamp_that_does_not_fit_in_64_bits_once_it_is_counted_in_ticks_is_refused_not_wrapped_round(string unit)
    {
        var precision = Enum.Parse<TimePrecision>(unit);
        Assert.Contains("outside the years", Error($"m x=1 {long.MaxValue}", precision));
        Assert.Contains("outside the years", Error($"m x=1 {long.MinValue}", precision));
        Assert.Contains("not a timestamp", Error($"m x=1 {long.MaxValue}0", precision));
    }

    [Fact]
    public void The_largest_and_smallest_nanosecond_counts_are_the_years_2262_and_1677()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(long.MaxValue / 100), One($"m x=1 {long.MaxValue}").Timestamp);
        Assert.Equal(2262, One($"m x=1 {long.MaxValue}").Timestamp!.Value.Year);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(long.MinValue / 100), One($"m x=1 {long.MinValue}").Timestamp);
        Assert.Equal(1677, One($"m x=1 {long.MinValue}").Timestamp!.Value.Year);
        Assert.Contains("not a timestamp", Error($"m x=1 {long.MaxValue}0"));
    }

    [Fact]
    public void A_timestamp_may_carry_a_plus_sign_and_leading_zeros()
    {
        var expected = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

        Assert.Equal(expected, One("m x=1 +1700000000", TimePrecision.Seconds).Timestamp);
        Assert.Equal(expected, One("m x=1 0001700000000", TimePrecision.Seconds).Timestamp);
    }

    [Fact]
    public void A_nanosecond_timestamp_is_cut_to_the_tick_toward_the_epoch_for_a_time_after_it_and_a_time_before_it()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch, One("m x=1 99").Timestamp);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(1), One("m x=1 100").Timestamp);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(-1), One("m x=1 -199").Timestamp);
    }

    [Fact]
    public void The_precision_is_only_the_unit_of_the_number_a_wrong_one_gives_a_wrong_but_valid_time_or_a_fault()
    {
        // 1700000000000000000 read as seconds is far beyond year 9999: refused, not taken for a time.
        Assert.Contains("outside the years", Error("m x=1 1700000000000000000", TimePrecision.Seconds));
        // The same seconds read as nanoseconds are 1.7 seconds after 1970: valid.
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(1700), One("m x=1 1700000000", TimePrecision.Nanoseconds).Timestamp);
    }

    [Theory]
    [InlineData("m x=1 1 2")]
    [InlineData("m x=1 1\t2")]
    [InlineData("m x=1 12abc")]
    [InlineData("m x=1 1e9")]
    [InlineData("m x=1 0x10")]
    [InlineData("m x=1 --1")]
    [InlineData("m x=1 1_0")]
    public void A_timestamp_that_is_more_than_one_whole_number_is_refused(string line)
    {
        var parsed = LineProtocol.Parse(line);

        Assert.Empty(parsed.Points);
        Assert.Single(parsed.Errors);
    }

    [Fact]
    public void A_tab_may_stand_between_the_fields_and_the_timestamp_and_after_it()
    {
        var point = One("m x=1,y=2\t1700000000000000000\t");

        Assert.Equal(2, point.Fields.Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), point.Timestamp);
    }

    // ---- lines and their numbers ----

    [Fact]
    public void A_carriage_return_alone_is_not_a_line_break()
    {
        var parsed = LineProtocol.Parse("a x=1\rb x=2");

        Assert.Empty(parsed.Points);
        Assert.Equal(1, Assert.Single(parsed.Errors).Line);
    }

    [Fact]
    public void A_line_that_ends_in_a_carriage_return_at_the_end_of_the_body_is_a_line()
    {
        Assert.Equal(["a"], LineProtocol.Parse("a x=1\r").Points.Select(point => point.Measurement));
        Assert.Equal(["a", "b"], LineProtocol.Parse("a x=1\r\nb x=2\r").Points.Select(point => point.Measurement));
    }

    [Fact]
    public void Lines_are_numbered_by_their_own_line_breaks_whatever_comes_before_them()
    {
        var parsed = LineProtocol.Parse("# c\r\n\r\n\n  \nbad1\r\n\n# c\nok x=1\r\nbad2 \r\n\"\r\nbad3");

        Assert.Equal([5, 9, 10, 11], parsed.Errors.Select(error => error.Line));
        Assert.Equal(["ok"], parsed.Points.Select(point => point.Measurement));
    }

    [Fact]
    public void The_line_after_a_string_that_ran_over_several_lines_is_numbered_by_the_lines_the_string_used()
    {
        var parsed = LineProtocol.Parse("a s=\"1\n2\n3\n4\"\nbad");

        Assert.Single(parsed.Points);
        Assert.Equal(5, Assert.Single(parsed.Errors).Line);
    }

    [Fact]
    public void A_line_that_is_a_comment_after_blanks_is_skipped_but_a_hash_inside_a_line_is_not_a_comment()
    {
        var parsed = LineProtocol.Parse("  \t# comment x=1\nm,k=#v x=1,s=\"#\"");

        Assert.Equal(["m"], parsed.Points.Select(point => point.Measurement));
        Assert.Equal("#v", parsed.Points[0].Tags[0].Value);
        Assert.Equal("#", Field(parsed.Points[0], "s").Text);
        // A hash after the fields is where the timestamp goes, and it is not one.
        Assert.Contains("not a timestamp", Error("n x=1 # trailing"));
    }

    // ---- sizes ----

    [Fact]
    public void A_line_may_have_many_fields_and_a_name_at_the_limit_in_each_place()
    {
        var name = new string('n', LineProtocol.MaxNameLength);
        var fields = string.Join(',', Enumerable.Range(0, 2000).Select(i => $"f{i}={i}i"));

        var point = One($"{name},{name}={name} {name}=1,{fields}");

        Assert.Equal(2001, point.Fields.Count);
        Assert.Equal(name, point.Tags[0].Key);
        Assert.Equal(name, point.Tags[0].Value);
        Assert.Equal(1999L, Field(point, "f1999").AsLong);
    }

    [Fact]
    public void A_name_one_over_the_limit_is_refused_in_each_place_and_a_string_value_has_no_limit_of_its_own()
    {
        var over = new string('n', LineProtocol.MaxNameLength + 1);
        var text = new string('s', 100_000);

        Assert.Contains("longer than", Error($"{over} x=1"));
        Assert.Contains("longer than", Error($"m,{over}=v x=1"));
        Assert.Contains("longer than", Error($"m,k={over} x=1"));
        Assert.Contains("longer than", Error($"m {over}=1"));
        Assert.Equal(text, Field(One($"m s=\"{text}\""), "s").Text);
    }

    [Fact]
    public void A_name_made_long_only_by_escapes_counts_by_what_it_is_once_they_are_taken_away()
    {
        var escaped = string.Concat(Enumerable.Repeat("\\ ", LineProtocol.MaxNameLength));

        Assert.Equal(LineProtocol.MaxNameLength, One($"{escaped} x=1").Measurement.Length);
    }

    [Fact]
    public void A_huge_number_of_tiny_bad_lines_is_read_in_one_pass_and_numbered_to_the_last()
    {
        var parsed = LineProtocol.Parse(string.Concat(Enumerable.Repeat("x\n", 50_000)) + "good v=1");

        Assert.Equal(50_000, parsed.ErrorCount);
        Assert.Equal(ParseResult.MaxKeptErrors, parsed.Errors.Count);
        Assert.Equal(Enumerable.Range(1, ParseResult.MaxKeptErrors), parsed.Errors.Select(error => error.Line));
        Assert.Equal(["good"], parsed.Points.Select(point => point.Measurement));
    }

    [Fact]
    public void A_body_of_one_enormous_line_is_read_without_trouble()
    {
        var line = "m " + string.Join(',', Enumerable.Range(0, 50_000).Select(i => $"f{i}=1"));

        var parsed = LineProtocol.Parse(line);

        Assert.Equal(0, parsed.ErrorCount);
        Assert.Equal(50_000, Assert.Single(parsed.Points).Fields.Count);
    }

    [Fact]
    public void Parsing_is_the_same_whatever_the_thread_culture_is()
    {
        InOddCulture(() =>
        {
            var point = One("m,K=V x=1.5,Y=true,z=-3i,w=+2i 1700000000000000000");

            Assert.Equal("K=V", point.TagText);
            Assert.Equal(1.5, Field(point, "x").AsDouble);
            Assert.True(Field(point, "Y").AsBool);
            Assert.Equal(-3, Field(point, "z").AsLong);
            Assert.Equal(2, Field(point, "w").AsLong);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), point.Timestamp);
        });
    }

    // ---- what the parser says about a point ----

    [Fact]
    public void A_point_that_was_read_has_its_tags_sorted_by_ordinal_order_and_its_fields_in_the_order_sent()
    {
        var point = One("m,b=1,B=2,a=3,é=4,Z=5 z=1,Z=2,a=3");

        Assert.Equal(["B", "Z", "a", "b", "é"], point.Tags.Select(tag => tag.Key));
        Assert.Equal(["z", "Z", "a"], point.Fields.Select(field => field.Key));
    }

    [Fact]
    public void Many_points_in_one_body_keep_the_order_they_came_in()
    {
        var body = new StringBuilder();
        for (var i = 0; i < 500; i++) body.Append("m").Append(i).Append(" v=").Append(i).Append("i\n");

        var parsed = LineProtocol.Parse(body.ToString());

        Assert.Equal(Enumerable.Range(0, 500).Select(i => $"m{i}"), parsed.Points.Select(point => point.Measurement));
        Assert.Equal(Enumerable.Range(0, 500).Select(i => (long)i), parsed.Points.Select(point => point.Fields[0].Value.AsLong));
    }
}
