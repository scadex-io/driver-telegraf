using System.Globalization;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// What a field's value is and how it reads: the five kinds, what the browse and the listing show of them, and which of them a tag of
/// each data type takes. Every cell of the table of kind and data type is asserted. No gateway needed.
/// </summary>
public sealed class FieldValueTests
{
    // ---- the kinds ----

    [Fact]
    public void A_kind_that_does_not_exist_is_refused_by_every_word_it_is_asked_for()
    {
        var nothing = (FieldKind)99;

        Assert.Throws<ArgumentOutOfRangeException>(() => nothing.Wire());
        Assert.Throws<ArgumentOutOfRangeException>(() => nothing.TagDataType());
        Assert.Equal("text", nothing.Article());
    }

    [Fact]
    public void Each_kind_is_introduced_the_way_a_sentence_about_it_needs()
    {
        Assert.Equal(["a float", "an integer", "an unsigned integer", "a boolean", "text"], Enum.GetValues<FieldKind>().Select(kind => kind.Article()));
    }

    // ---- the value ----

    [Fact]
    public void A_value_holds_what_it_was_made_from_in_every_kind()
    {
        Assert.Equal(-2.5, FieldValue.Float(-2.5).AsDouble);
        Assert.Equal(long.MinValue, FieldValue.Integer(long.MinValue).AsLong);
        Assert.Equal(ulong.MaxValue, FieldValue.Unsigned(ulong.MaxValue).AsUnsigned);
        Assert.True(FieldValue.Boolean(true).AsBool);
        Assert.False(FieldValue.Boolean(false).AsBool);
        Assert.Equal("t", FieldValue.String("t").Text);
        Assert.Null(FieldValue.Float(1).Text);
    }

    [Fact]
    public void A_number_reads_as_a_double_in_the_kinds_that_are_numbers_and_as_not_a_number_in_the_others()
    {
        Assert.Equal(5.0, FieldValue.Integer(5).AsDouble);
        Assert.Equal(-5.0, FieldValue.Integer(-5).AsDouble);
        Assert.Equal(18446744073709551615.0, FieldValue.Unsigned(ulong.MaxValue).AsDouble);
        Assert.Equal(9223372036854775808.0, FieldValue.Unsigned(1UL << 63).AsDouble);
        Assert.True(double.IsNaN(FieldValue.Boolean(true).AsDouble));
        Assert.True(double.IsNaN(FieldValue.String("5").AsDouble));
    }

    [Fact]
    public void A_double_goes_through_the_bits_unchanged_even_the_ones_a_decimal_cannot_say()
    {
        foreach (var value in new[] { 0.0, -0.0, double.Epsilon, double.MaxValue, double.MinValue, Math.PI, 1.0 / 3 })
            Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(FieldValue.Float(value).AsDouble));
    }

    [Fact]
    public void The_same_numbers_in_different_kinds_are_different_values()
    {
        Assert.NotEqual(FieldValue.Integer(5), FieldValue.Unsigned(5));
        Assert.NotEqual(FieldValue.Integer(1), FieldValue.Boolean(true));
        Assert.NotEqual(FieldValue.Float(0), FieldValue.Integer(0));
        Assert.Equal(FieldValue.String("a"), FieldValue.String("a"));
        Assert.NotEqual(FieldValue.String("a"), FieldValue.String("b"));
    }

    // ---- what it is as a tag value ----

    [Fact]
    public void A_field_becomes_the_runtime_value_of_its_own_kind()
    {
        Assert.Equal(ScadexValueKind.Double, FieldValue.Float(1.5).ToValue().Kind);
        Assert.Equal(1.5, FieldValue.Float(1.5).ToValue().Value);
        Assert.Equal(ulong.MaxValue, FieldValue.Unsigned(ulong.MaxValue).ToValue().Value);
        Assert.Equal(long.MinValue, FieldValue.Integer(long.MinValue).ToValue().Value);
        Assert.Equal(true, FieldValue.Boolean(true).ToValue().Value);
        Assert.Equal("", new FieldValue(FieldKind.Text, 0, null).ToValue().Value);
        Assert.Equal(ScadexValueKind.String, new FieldValue(FieldKind.Text, 0, null).ToValue().Kind);
    }

    // ---- what a person sees of it ----

    [Theory]
    [InlineData(38.6, "38.6")]
    [InlineData(5.0, "5")]
    [InlineData(-0.5, "-0.5")]
    [InlineData(0.1, "0.1")]
    [InlineData(1e21, "1E+21")]
    [InlineData(1e-7, "1E-07")]
    [InlineData(123456789.123456789, "123456789.12345679")]
    [InlineData(double.MaxValue, "1.7976931348623157E+308")]
    public void A_float_is_shown_as_the_shortest_text_that_reads_back_as_the_same_number_whatever_the_culture(double value, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        odd.NumberFormat.NumberDecimalSeparator = ",";
        CultureInfo.CurrentCulture = odd;
        try
        {
            Assert.Equal(expected, FieldValue.Float(value).Display());
            Assert.Equal(value, double.Parse(FieldValue.Float(value).Display(), CultureInfo.InvariantCulture));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Integers_and_flags_are_shown_as_written_and_a_string_is_shown_whole_up_to_its_limit()
    {
        Assert.Equal("-9223372036854775808", FieldValue.Integer(long.MinValue).Display());
        Assert.Equal("18446744073709551615", FieldValue.Unsigned(ulong.MaxValue).Display());
        Assert.Equal("true", FieldValue.Boolean(true).Display());
        Assert.Equal("false", FieldValue.Boolean(false).Display());
        Assert.Equal("", FieldValue.String("").Display());
        Assert.Equal("", new FieldValue(FieldKind.Text, 0, null).Display());
        var limit = new string('s', FieldValue.MaxShownText);
        Assert.Equal(limit, FieldValue.String(limit).Display());
    }

    [Fact]
    public void A_string_one_over_the_limit_is_cut_to_the_limit_and_marked_and_the_stored_text_is_not_changed()
    {
        var text = new string('s', FieldValue.MaxShownText + 1);
        var value = FieldValue.String(text);

        Assert.Equal(new string('s', FieldValue.MaxShownText) + "...", value.Display());
        Assert.Equal(text, value.Text);
        Assert.Equal(text, value.ToValue().Value);
    }

    [Fact]
    public void The_listing_has_json_numbers_booleans_and_text_and_a_long_text_cut_as_the_browse_cuts_it()
    {
        Assert.Equal(1.5, FieldValue.Float(1.5).ToJson());
        Assert.Equal(-3L, FieldValue.Integer(-3).ToJson());
        Assert.Equal(ulong.MaxValue, FieldValue.Unsigned(ulong.MaxValue).ToJson());
        Assert.Equal(true, FieldValue.Boolean(true).ToJson());
        Assert.Equal("hi", FieldValue.String("hi").ToJson());
        Assert.Equal(new string('s', FieldValue.MaxShownText) + "...", FieldValue.String(new string('s', 1000)).ToJson());
    }

    // ---- which field a tag takes ----

    private static readonly FieldValue[] OneOfEachKind =
    [
        FieldValue.Float(2.5), FieldValue.Integer(7), FieldValue.Unsigned(7), FieldValue.Boolean(true), FieldValue.String("seven"),
    ];

    public static TheoryData<int, string[]> Takes => new()
    {
        // The data type of the tag, then what each of float 2.5, integer 7, unsigned 7, boolean and text becomes: a value or "-".
        { 0, ["Double:2.5", "Int64:7", "UInt64:7", "Boolean:True", "String:seven"] },
        { 11, ["Double:2.5", "Double:7", "Double:7", "-", "-"] },
        { 10, ["Double:2.5", "Double:7", "Double:7", "-", "-"] },
        { 8, ["-", "Int64:7", "Int64:7", "-", "-"] },
        { 6, ["-", "Int64:7", "Int64:7", "-", "-"] },
        { 9, ["-", "UInt64:7", "UInt64:7", "-", "-"] },
        { 7, ["-", "UInt64:7", "UInt64:7", "-", "-"] },
        { 1, ["-", "-", "-", "Boolean:True", "-"] },
        { 12, ["-", "-", "-", "-", "String:seven"] },
        { 2, ["-", "-", "-", "-", "-"] },
        { 5, ["-", "-", "-", "-", "-"] },
        { 13, ["-", "-", "-", "-", "-"] },
        { -1, ["-", "-", "-", "-", "-"] },
        { 99, ["-", "-", "-", "-", "-"] },
    };

    [Theory]
    [MemberData(nameof(Takes))]
    public void A_tag_of_each_data_type_takes_the_kinds_it_can_hold_and_refuses_the_rest(int dataType, string[] expected)
    {
        var got = OneOfEachKind.Select(field =>
        {
            var (value, problem) = TagValues.Fit(field, dataType);
            Assert.Equal(value is null, problem is not null);
            return value is null ? "-" : $"{value.Kind}:{Convert.ToString(value.Value, CultureInfo.InvariantCulture)}";
        });

        Assert.Equal(expected, got);
    }

    [Theory]
    [InlineData(6, int.MaxValue, true)]
    [InlineData(6, (long)int.MaxValue + 1, false)]
    [InlineData(6, int.MinValue, true)]
    [InlineData(6, (long)int.MinValue - 1, false)]
    [InlineData(7, 0, true)]
    [InlineData(7, -1, false)]
    [InlineData(7, uint.MaxValue, true)]
    [InlineData(7, (long)uint.MaxValue + 1, false)]
    [InlineData(8, long.MaxValue, true)]
    [InlineData(8, long.MinValue, true)]
    [InlineData(9, 0, true)]
    [InlineData(9, -1, false)]
    [InlineData(9, long.MaxValue, true)]
    public void A_whole_number_tag_takes_an_integer_inside_its_range_and_not_one_outside_it(int dataType, long number, bool fits)
    {
        var (value, problem) = TagValues.Fit(FieldValue.Integer(number), dataType);

        Assert.Equal(fits, value is not null);
        if (!fits) Assert.Contains($"The value {number} is outside its range.", problem);
        if (fits) Assert.Equal(number, Convert.ToInt64(value!.Value));
    }

    [Theory]
    [InlineData(6, (ulong)int.MaxValue, true)]
    [InlineData(6, (ulong)int.MaxValue + 1, false)]
    [InlineData(7, (ulong)uint.MaxValue, true)]
    [InlineData(7, (ulong)uint.MaxValue + 1, false)]
    [InlineData(8, (ulong)long.MaxValue, true)]
    [InlineData(8, (ulong)long.MaxValue + 1, false)]
    [InlineData(9, ulong.MaxValue, true)]
    public void A_whole_number_tag_takes_an_unsigned_integer_inside_its_range_and_not_one_outside_it(int dataType, ulong number, bool fits)
    {
        var (value, problem) = TagValues.Fit(FieldValue.Unsigned(number), dataType);

        Assert.Equal(fits, value is not null);
        if (!fits) Assert.Contains($"The value {number} is outside its range.", problem);
    }

    [Fact]
    public void A_float_is_never_cut_down_to_a_whole_number_tag_even_when_it_is_a_whole_number()
    {
        foreach (var dataType in new[] { 6, 7, 8, 9 })
        {
            var (value, problem) = TagValues.Fit(FieldValue.Float(5), dataType);

            Assert.Null(value);
            Assert.StartsWith("The agent sent a float, which doesn't fit this tag's data type (", problem);
            Assert.DoesNotContain("outside its range", problem);
        }
    }

    [Fact]
    public void A_refusal_names_what_the_agent_sent_and_what_the_tag_is_so_it_can_be_read_in_the_tags_quality()
    {
        Assert.Equal("The agent sent text, which doesn't fit this tag's data type (Double).", TagValues.Fit(FieldValue.String("x"), 11).Problem);
        Assert.Equal("The agent sent a boolean, which doesn't fit this tag's data type (String).", TagValues.Fit(FieldValue.Boolean(true), 12).Problem);
        Assert.Equal("The agent sent an integer, which doesn't fit this tag's data type (Boolean).", TagValues.Fit(FieldValue.Integer(1), 1).Problem);
        Assert.Equal("The agent sent an unsigned integer, which doesn't fit this tag's data type (Int32). The value 3000000000 is outside its range.", TagValues.Fit(FieldValue.Unsigned(3_000_000_000), 6).Problem);
        Assert.Equal("A tag with data type 13 can't take what an agent sends. Use Double, Int64, UInt64, Boolean or String.", TagValues.Fit(FieldValue.Float(1), 13).Problem);
        Assert.Equal("A tag with data type -1 can't take what an agent sends. Use Double, Int64, UInt64, Boolean or String.", TagValues.Fit(FieldValue.Float(1), -1).Problem);
    }

    [Fact]
    public void The_type_names_are_the_ones_the_tag_editor_lists_and_any_other_code_has_no_name()
    {
        Assert.Equal(
            ["Boolean", "Int32", "UInt32", "Int64", "UInt64", "Float", "Double", "String"],
            new[] { 1, 6, 7, 8, 9, 10, 11, 12 }.Select(TagValues.TypeName));
        Assert.All(new[] { -1, 0, 2, 3, 4, 5, 13, 100 }, code => Assert.Null(TagValues.TypeName(code)));
    }

    [Fact]
    public void The_data_type_a_field_proposes_for_its_tag_is_one_that_tag_takes_that_field_in()
    {
        foreach (var field in OneOfEachKind)
            Assert.NotNull(TagValues.Fit(field, field.Kind.TagDataType()).Value);
    }
}
