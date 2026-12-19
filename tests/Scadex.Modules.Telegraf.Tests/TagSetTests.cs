using System.Text.Json;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// The spelling of a tag set (what a series id and a binding both use), the id of a series, and the browse ids that name a step down
/// the catalog. Beyond what <see cref="TelegrafSeriesTests"/> covers. No gateway needed.
/// </summary>
public sealed class TagSetTests
{
    private static KeyValuePair<string, string> Tag(string key, string value) => new(key, value);

    // ---- sorting and the canonical text ----

    [Fact]
    public void No_tags_and_one_tag_need_no_sorting_and_are_given_back_as_they_are()
    {
        Assert.Empty(TagSets.Sort([]));
        Assert.Same(TagSets.None, TagSets.Sort([]));
        Assert.Equal([Tag("a", "1")], TagSets.Sort([Tag("a", "1")]));
        Assert.Equal("", TagSets.Canonical(TagSets.None));
    }

    [Fact]
    public void Tags_are_sorted_by_ordinal_key_and_a_repeated_key_keeps_its_last_value()
    {
        var sorted = TagSets.Sort([Tag("b", "1"), Tag("B", "2"), Tag("a", "3"), Tag("b", "4"), Tag("é", "5"), Tag("Z", "6")]);

        Assert.Equal([Tag("B", "2"), Tag("Z", "6"), Tag("a", "3"), Tag("b", "4"), Tag("é", "5")], sorted);
    }

    [Fact]
    public void Sorting_does_not_touch_the_list_it_is_given()
    {
        List<KeyValuePair<string, string>> given = [Tag("b", "1"), Tag("a", "2")];

        _ = TagSets.Sort(given);

        Assert.Equal(["b", "a"], given.Select(tag => tag.Key));
    }

    [Theory]
    [InlineData("a", "b", "a=b")]
    [InlineData("a b", "c d", "a\\ b=c\\ d")]
    [InlineData("a,b", "c=d", "a\\,b=c\\=d")]
    [InlineData("a\\b", "c\\", "a\\\\b=c\\\\")]
    [InlineData("=", ",", "\\==\\,")]
    [InlineData("é中", "\U0001F600", "é中=\U0001F600")]
    public void A_name_and_a_value_are_written_with_a_backslash_before_each_character_that_would_end_them(string key, string value, string expected)
    {
        Assert.Equal(expected, TagSets.Canonical([Tag(key, value)]));
    }

    [Fact]
    public void Several_tags_are_joined_by_commas_in_the_order_they_are_given()
    {
        Assert.Equal("a=1,b=2,c=3", TagSets.Canonical([Tag("a", "1"), Tag("b", "2"), Tag("c", "3")]));
    }

    [Fact]
    public void A_label_is_for_people_and_says_no_tags_when_there_are_none()
    {
        Assert.Equal("no tags", TagSets.Label([]));
        Assert.Equal("cpu=cpu0", TagSets.Label([Tag("cpu", "cpu0")]));
        Assert.Equal("cpu=cpu0, host=h 1", TagSets.Label([Tag("cpu", "cpu0"), Tag("host", "h 1")]));
    }

    // ---- reading a tag set ----

    [Theory]
    [InlineData("a=1", "a=1")]
    [InlineData("  a = 1  ", "a=1")]
    [InlineData("a=1 , b=2", "a=1,b=2")]
    [InlineData("b=2,a=1", "a=1,b=2")]
    [InlineData("a=1,,b=2", "a=1,b=2")]
    [InlineData(",a=1,", "a=1")]
    [InlineData(" , ", "")]
    [InlineData("a=b=c", "a=b\\=c")]
    [InlineData("a=1,b=\\ x", "a=1,b=\\ x")]
    [InlineData("a=\\ x\\ ", "a=\\ x\\ ")]
    [InlineData("a\\,b=c\\,d", "a\\,b=c\\,d")]
    [InlineData("a\\\\=b\\\\", "a\\\\=b\\\\")]
    public void A_tag_set_as_a_person_types_it_is_read_and_written_back_in_the_one_canonical_spelling(string typed, string canonical)
    {
        Assert.True(TagSets.TryParse(typed, out var tags, out var error), error);

        Assert.Equal(canonical, TagSets.Canonical(tags));
    }

    [Fact]
    public void A_backslash_before_anything_that_is_not_special_stays_a_backslash_and_one_at_the_end_too()
    {
        Assert.True(TagSets.TryParse("p=C:\\temp\\n", out var tags, out _));
        Assert.Equal("C:\\temp\\n", Assert.Single(tags).Value);
        Assert.True(TagSets.TryParse("a=b\\", out var tail, out _));
        Assert.Equal("b\\", Assert.Single(tail).Value);
    }

    [Fact]
    public void An_escaped_space_at_the_edge_of_a_name_or_value_is_kept_and_an_unescaped_one_is_not()
    {
        Assert.True(TagSets.TryParse("\\ a\\ = \\ b\\ ", out var tags, out var error), error);

        Assert.Equal(new KeyValuePair<string, string>(" a ", " b "), Assert.Single(tags));
    }

    [Theory]
    [InlineData("host", "'host' has no value")]
    [InlineData("a=1,host", "'host' has no value")]
    [InlineData("host=", "Tag 'host' has no value")]
    [InlineData("host=  ", "Tag 'host' has no value")]
    [InlineData("=h", "no name")]
    [InlineData("  =h", "no name")]
    [InlineData("a=1,a=1", "given twice")]
    [InlineData("a=1,b=2,a=3", "Tag 'a' is given twice")]
    public void A_tag_set_that_is_not_one_is_refused_in_a_sentence_and_gives_no_tags(string text, string expected)
    {
        Assert.False(TagSets.TryParse(text, out var tags, out var error));

        Assert.Contains(expected, error);
        Assert.Empty(tags);
    }

    [Fact]
    public void A_name_that_is_one_escaped_space_is_a_name()
    {
        Assert.True(TagSets.TryParse("\\ =x", out var tags, out var error), error);

        Assert.Equal(new KeyValuePair<string, string>(" ", "x"), Assert.Single(tags));
    }

    [Fact]
    public void A_name_or_value_at_the_limit_is_read_and_one_over_it_is_refused()
    {
        var limit = new string('x', LineProtocol.MaxNameLength);

        Assert.True(TagSets.TryParse($"{limit}={limit}", out var tags, out _));
        Assert.Equal(limit, tags[0].Key);
        Assert.False(TagSets.TryParse($"{limit}x=v", out _, out var keyError));
        Assert.False(TagSets.TryParse($"k={limit}x", out _, out var valueError));
        Assert.Contains("longer than", keyError);
        Assert.Contains("longer than", valueError);
    }

    [Fact]
    public void Reading_never_throws_whatever_it_is_given()
    {
        var random = new Random(31);
        var alphabet = "\\,= ab\u00e9\t";
        for (var round = 0; round < 4000; round++)
        {
            var text = new string(Enumerable.Range(0, random.Next(0, 24)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());

            var ok = TagSets.TryParse(text, out var tags, out var error);

            Assert.Equal(ok, error is null);
            if (!ok) Assert.Empty(tags);
            else Assert.All(tags, tag => Assert.False(tag.Key.Length == 0 || tag.Value.Length == 0));
        }
    }

    /// <summary>
    /// What the browse shows and what a binding says have to be one spelling, or a proposal would follow no series: whatever tags a point
    /// carries, its canonical text reads back as the same tags.
    /// </summary>
    [Fact]
    public void Any_tag_set_that_a_point_can_hold_reads_back_from_its_canonical_text_as_itself()
    {
        var random = new Random(97);
        var alphabet = "\\,= ab\u00e9\tZ";
        string Piece() => new(Enumerable.Range(0, random.Next(1, 8)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
        for (var round = 0; round < 3000; round++)
        {
            var tags = Enumerable.Range(0, random.Next(0, 5)).Select(_ => Tag(Piece(), Piece())).ToList();
            var sorted = TagSets.Sort(tags);

            var text = TagSets.Canonical(sorted);

            Assert.True(TagSets.TryParse(text, out var back, out var error), $"{text}: {error}");
            Assert.Equal(sorted, back);
        }
    }

    // ---- series ids and browse ids ----

    [Fact]
    public void A_series_key_is_for_a_person_and_a_name_with_a_bar_in_it_is_no_problem_because_it_is_not_read_back()
    {
        var id = new SeriesId("a|b", "k=v", "f|g");

        Assert.Equal("a|b|k=v|f|g", id.Key);
        Assert.Equal(new SeriesId("a|b", "k=v", "f|g"), id);
        Assert.NotEqual(new SeriesId("a", "b|k=v", "f|g"), id);
        Assert.Equal(id.GetHashCode(), new SeriesId("a|b", "k=v", "f|g").GetHashCode());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("a|b|c")]
    [InlineData("||")]
    [InlineData("|a|")]
    [InlineData("\\")]
    [InlineData("\\|")]
    [InlineData("\\\\|\\")]
    [InlineData("a\\b|c\\|d")]
    public void A_browse_id_reads_back_into_the_parts_it_was_made_from(string joined)
    {
        // The parts that went in: split the sample at its own bars to get a list, then make an id and read it back.
        var parts = joined.Split('|');

        Assert.Equal(parts, BrowseIds.Split(BrowseIds.Join(parts)));
    }

    [Fact]
    public void Browse_ids_of_any_parts_read_back_whatever_characters_the_parts_hold()
    {
        var random = new Random(5);
        var alphabet = "\\|=, ab\u00e9";
        for (var round = 0; round < 3000; round++)
        {
            var parts = Enumerable.Range(0, random.Next(1, 5))
                .Select(_ => new string(Enumerable.Range(0, random.Next(0, 7)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray()))
                .ToArray();

            Assert.Equal(parts, BrowseIds.Split(BrowseIds.Join(parts)));
        }
    }

    [Fact]
    public void A_browse_id_that_was_not_made_by_the_module_is_still_split_without_a_fault()
    {
        Assert.Equal([""], BrowseIds.Split(""));
        Assert.Equal(["", ""], BrowseIds.Split("|"));
        Assert.Equal(["a", "", "b"], BrowseIds.Split("a||b"));
        Assert.Equal(["a\\"], BrowseIds.Split("a\\"));
        Assert.Equal(["a\\x"], BrowseIds.Split("a\\x"));
        Assert.Equal(["a|b"], BrowseIds.Split("a\\|b"));
    }

    // ---- the binding as a tag document ----

    private static (TelegrafBinding? Binding, string? Error) Parse(string document) =>
        TelegrafBinding.Parse(JsonDocument.Parse(document).RootElement);

    [Fact]
    public void A_binding_measurement_and_field_are_trimmed_but_the_tags_text_is_read_by_its_own_rules()
    {
        var (binding, error) = Parse("""{"measurement":"  cpu ","field":" usage_idle\t","tags":"  host = h  "}""");

        Assert.Null(error);
        Assert.Equal(new TelegrafBinding("cpu", "host=h", "usage_idle"), binding);
    }

    [Theory]
    [InlineData("""{"measurement":5,"field":"f"}""", "measurement")]
    [InlineData("""{"measurement":null,"field":"f"}""", "measurement")]
    [InlineData("""{"measurement":"","field":"f"}""", "measurement")]
    [InlineData("""{"measurement":"m","field":5}""", "field")]
    [InlineData("""{"measurement":"m","field":"  "}""", "field")]
    [InlineData("""{"measurement":"m"}""", "field")]
    [InlineData("""{}""", "measurement")]
    [InlineData("""null""", "which series")]
    [InlineData("""5""", "which series")]
    [InlineData("\"m\"", "which series")]
    [InlineData("""[{"measurement":"m","field":"f"}]""", "which series")]
    public void A_binding_with_no_measurement_or_field_or_that_is_not_an_object_says_what_the_tag_needs(string document, string expected)
    {
        var (binding, error) = Parse(document);

        Assert.Null(binding);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_binding_name_at_the_limit_is_taken_and_one_over_it_is_refused()
    {
        var limit = new string('n', LineProtocol.MaxNameLength);

        Assert.NotNull(Parse($$$"""{"measurement":"{{{limit}}}","field":"{{{limit}}}"}""").Binding);
        Assert.Contains("longer than", Parse($$$"""{"measurement":"{{{limit}}}x","field":"f"}""").Error);
        Assert.Contains("longer than", Parse($$$"""{"measurement":"m","field":"{{{limit}}}x"}""").Error);
    }

    [Fact]
    public void Tags_given_as_an_object_may_hold_numbers_and_booleans_and_nested_values_as_their_json_text()
    {
        var (binding, error) = Parse("""{"measurement":"m","field":"f","tags":{"n":12,"b":true,"s":"x y","o":{"a":1}}}""");

        Assert.Null(error);
        Assert.Equal("b=true,n=12,o={\"a\":1},s=x\\ y", binding!.Tags);
    }

    [Theory]
    [InlineData("""{"measurement":"m","field":"f","tags":{"":"v"}}""")]
    [InlineData("""{"measurement":"m","field":"f","tags":{"k":""}}""")]
    public void Tags_given_as_an_object_with_an_empty_name_or_value_are_refused(string document)
    {
        var (binding, error) = Parse(document);

        Assert.Null(binding);
        Assert.Contains("has no value", error);
    }

    [Fact]
    public void Tags_that_are_null_or_empty_or_left_out_bind_to_a_series_with_no_tags()
    {
        foreach (var tags in new[] { "", ",\"tags\":null", ",\"tags\":\"\"", ",\"tags\":\"  \"", ",\"tags\":{}" })
        {
            var (binding, error) = Parse("{\"measurement\":\"m\",\"field\":\"f\"" + tags + "}");

            Assert.Null(error);
            Assert.Equal(new SeriesId("m", "", "f"), binding!.Series);
        }
    }

    [Fact]
    public void A_proposed_binding_whose_tags_are_awkward_reads_back_as_the_same_series()
    {
        var tags = TagSets.Sort([Tag("a b", "x,y=z"), Tag("back\\slash", " lead "), Tag("é", "中")]);
        var original = new TelegrafBinding("my meas", TagSets.Canonical(tags), "f 1");

        var document = JsonSerializer.SerializeToElement(original.ToDocument());
        var (again, error) = TelegrafBinding.Parse(document);

        Assert.Null(error);
        Assert.Equal(original, again);
        Assert.Equal(original.Series, again!.Series);
        Assert.Equal(original, TelegrafBinding.Of(original.Series));
    }

    [Fact]
    public void A_binding_document_lists_the_measurement_first_then_the_tags_when_there_are_any_and_the_field()
    {
        Assert.Equal(["measurement", "tags", "field"], new TelegrafBinding("m", "k=v", "f").ToDocument().Keys);
        Assert.Equal(["measurement", "field"], new TelegrafBinding("m", "", "f").ToDocument().Keys);
    }

    // ---- the path a discovered series is suggested ----

    [Theory]
    [InlineData("usage_idle", "usage_idle")]
    [InlineData("a.b.c", "a_b_c")]
    [InlineData("a b", "a_b")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("a-b_c", "a-b_c")]
    [InlineData("é中😀", "é中__")]
    [InlineData("", "_")]
    [InlineData("[ ]", "___")]
    [InlineData("ǅ", "ǅ")]
    public void A_name_becomes_one_path_segment_of_letters_digits_dashes_and_underscores(string name, string expected)
    {
        Assert.Equal(expected, TelegrafModule.Segment(name));
    }

    private static SeriesEntry Entry(string measurement, string tags, string field)
    {
        Assert.True(TagSets.TryParse(tags, out var parsed, out var error), error);
        return new SeriesEntry(new SeriesId(measurement, TagSets.Canonical(parsed), field), parsed, FieldValue.Float(1), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1);
    }

    [Theory]
    [InlineData("cpu", "", "usage", "cpu.usage")]
    [InlineData("cpu", "host=h", "usage", "cpu.h.usage")]
    [InlineData("cpu", "host=h,cpu=cpu0", "usage", "cpu.cpu0_h.usage")]
    [InlineData("cpu", "host=h.local", "usage.idle", "cpu.h_local.usage_idle")]
    [InlineData("disk io", "path=/var/log", "read bytes", "disk_io._var_log.read_bytes")]
    [InlineData("m", "k=%", "f", "m._.f")]
    [InlineData("", "", "", "_._")]
    public void The_suggested_name_is_the_measurement_the_tag_values_joined_and_the_field_each_one_segment(string measurement, string tags, string field, string expected)
    {
        Assert.Equal(expected, TelegrafModule.SuggestedName(Entry(measurement, tags, field)));
    }

    [Fact]
    public void A_series_with_bars_and_backslashes_in_every_part_survives_its_browse_id_and_its_binding_document()
    {
        var entry = Entry("m|x", "a=b|c,d=e", "f\\g");
        var parts = BrowseIds.Split(BrowseIds.Join(entry.Id.Measurement, entry.Id.Tags, entry.Id.Field));
        Assert.True(TagSets.TryParse(parts[1], out var tags, out _));

        var (binding, error) = TelegrafBinding.Parse(JsonSerializer.SerializeToElement(TelegrafBinding.Of(entry.Id).ToDocument()));

        Assert.Equal(entry.Id, new SeriesId(parts[0], TagSets.Canonical(tags), parts[2]));
        Assert.Null(error);
        Assert.Equal(entry.Id, binding!.Series);
    }
}
