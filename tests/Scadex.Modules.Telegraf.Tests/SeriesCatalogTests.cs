namespace Scadex.Modules.Telegraf.Tests;

/// <summary>The series an agent has sent: what the catalog keeps of each, how it ages, and how it behaves when it is full. Beyond what <see cref="TelegrafSeriesTests"/> covers.</summary>
public sealed class SeriesCatalogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    private static TelegrafPoint Point(string line) => TelegrafTestHelpers.Points(line)[0];

    private static SeriesId Id(string measurement, string tags, string field) => new(measurement, tags, field);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void A_catalog_that_can_hold_no_series_is_refused(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeriesCatalog(capacity));
    }

    [Fact]
    public void A_new_catalog_is_empty_and_has_the_default_capacity()
    {
        var catalog = new SeriesCatalog();

        Assert.Equal(0, catalog.Count);
        Assert.Equal(0, catalog.Evicted);
        Assert.Equal(SeriesCatalog.DefaultCapacity, catalog.Capacity);
        Assert.Equal(5000, SeriesCatalog.DefaultCapacity);
        Assert.Empty(catalog.List());
        Assert.False(catalog.TryGet(Id("m", "", "x"), out var entry));
        Assert.Null(entry);
    }

    [Fact]
    public void A_point_with_several_fields_is_one_series_for_each_and_each_is_seen_once()
    {
        var catalog = new SeriesCatalog();

        catalog.Observe(Point("m,k=v a=1,b=2i,c=\"x\",d=t,e=3u"), T0, T0);

        Assert.Equal(5, catalog.Count);
        Assert.Equal(
            [FieldKind.Float, FieldKind.Integer, FieldKind.Text, FieldKind.Boolean, FieldKind.Unsigned],
            "abcde".Select(field => { catalog.TryGet(Id("m", "k=v", field.ToString()), out var entry); return entry.Kind; }));
        Assert.All(catalog.List(), entry => Assert.Equal(1, entry.Points));
    }

    [Fact]
    public void The_same_field_twice_in_one_point_is_seen_twice_and_the_last_value_is_kept()
    {
        var catalog = new SeriesCatalog();

        catalog.Observe(Point("m x=1,x=2"), T0, T0);

        Assert.True(catalog.TryGet(Id("m", "", "x"), out var entry));
        Assert.Equal(2, entry.Points);
        Assert.Equal(2.0, entry.Last.AsDouble);
    }

    [Fact]
    public void A_point_with_the_same_time_as_the_one_before_replaces_the_value_and_one_a_tick_older_does_not()
    {
        var catalog = new SeriesCatalog();
        catalog.Observe(Point("m x=1"), T0, T0);

        catalog.Observe(Point("m x=2"), T0, T0.AddSeconds(1));
        catalog.TryGet(Id("m", "", "x"), out var same);
        catalog.Observe(Point("m x=3"), T0.AddTicks(-1), T0.AddSeconds(2));
        catalog.TryGet(Id("m", "", "x"), out var older);

        Assert.Equal(2.0, same.Last.AsDouble);
        Assert.Equal(2.0, older.Last.AsDouble);
        Assert.Equal(T0, older.PointTime);
        Assert.Equal(T0.AddSeconds(2), older.LastSeen);
        Assert.Equal(3, older.Points);
    }

    [Fact]
    public void A_series_that_changes_kind_takes_the_new_kind_with_its_value()
    {
        var catalog = new SeriesCatalog();
        catalog.Observe(Point("m x=1"), T0, T0);

        catalog.Observe(Point("m x=\"text\""), T0.AddSeconds(1), T0.AddSeconds(1));

        Assert.True(catalog.TryGet(Id("m", "", "x"), out var entry));
        Assert.Equal(FieldKind.Text, entry.Kind);
        Assert.Equal("text", entry.Last.Text);
        Assert.Equal(1, catalog.Count);
    }

    [Fact]
    public void An_entry_that_was_read_is_a_snapshot_and_does_not_change_when_the_series_is_seen_again()
    {
        var catalog = new SeriesCatalog();
        catalog.Observe(Point("m x=1"), T0, T0);
        catalog.TryGet(Id("m", "", "x"), out var before);
        var listed = catalog.List();

        catalog.Observe(Point("m x=2"), T0.AddSeconds(5), T0.AddSeconds(5));

        Assert.Equal(1.0, before.Last.AsDouble);
        Assert.Equal(1, before.Points);
        Assert.Equal(1.0, listed[0].Last.AsDouble);
        catalog.TryGet(Id("m", "", "x"), out var after);
        Assert.Equal(2.0, after.Last.AsDouble);
    }

    [Fact]
    public void An_entry_keeps_the_tags_as_they_came_in_and_the_series_that_differ_only_in_tags_are_apart()
    {
        var catalog = new SeriesCatalog();

        catalog.Observe(Point("m,host=a,rack=1 x=1"), T0, T0);
        catalog.Observe(Point("m,rack=1,host=b x=2"), T0, T0);
        catalog.Observe(Point("m x=3"), T0, T0);

        Assert.Equal(3, catalog.Count);
        catalog.TryGet(Id("m", "host=a,rack=1", "x"), out var a);
        Assert.Equal(["host", "rack"], a.Tags.Select(tag => tag.Key));
        catalog.TryGet(Id("m", "host=b,rack=1", "x"), out var b);
        Assert.Equal(2.0, b.Last.AsDouble);
        catalog.TryGet(Id("m", "", "x"), out var none);
        Assert.Empty(none.Tags);
    }

    [Fact]
    public void A_catalog_of_one_keeps_only_the_series_seen_last_and_counts_what_it_forgot()
    {
        var catalog = new SeriesCatalog(capacity: 1);

        catalog.Observe(Point("a x=1"), T0, T0);
        catalog.Observe(Point("b x=1"), T0, T0);
        catalog.Observe(Point("c x=1"), T0, T0);

        Assert.Equal(1, catalog.Count);
        Assert.Equal(2, catalog.Evicted);
        Assert.Equal(["c"], catalog.List().Select(entry => entry.Id.Measurement));
    }

    [Fact]
    public void A_point_with_more_fields_than_the_catalog_holds_keeps_the_last_ones()
    {
        var catalog = new SeriesCatalog(capacity: 2);

        catalog.Observe(Point("m a=1,b=2,c=3,d=4"), T0, T0);

        Assert.Equal(["c", "d"], catalog.List().Select(entry => entry.Id.Field));
        Assert.Equal(2, catalog.Evicted);
    }

    [Fact]
    public void Only_seeing_a_series_makes_it_recent_and_looking_it_up_or_listing_does_not()
    {
        var catalog = new SeriesCatalog(capacity: 2);
        catalog.Observe(Point("a x=1"), T0, T0);
        catalog.Observe(Point("b x=1"), T0, T0);

        _ = catalog.TryGet(Id("a", "", "x"), out _);
        _ = catalog.List();
        catalog.Observe(Point("c x=1"), T0, T0);

        Assert.False(catalog.TryGet(Id("a", "", "x"), out _));
        Assert.True(catalog.TryGet(Id("b", "", "x"), out _));
        Assert.True(catalog.TryGet(Id("c", "", "x"), out _));
    }

    [Fact]
    public void A_series_that_was_forgotten_and_comes_back_starts_again_from_one_point()
    {
        var catalog = new SeriesCatalog(capacity: 1);
        catalog.Observe(Point("a x=1"), T0, T0);
        catalog.Observe(Point("a x=2"), T0, T0);
        catalog.Observe(Point("b x=1"), T0, T0);

        catalog.Observe(Point("a x=9"), T0, T0);

        Assert.True(catalog.TryGet(Id("a", "", "x"), out var entry));
        Assert.Equal(1, entry.Points);
        Assert.Equal(9.0, entry.Last.AsDouble);
        Assert.Equal(2, catalog.Evicted);
    }

    [Fact]
    public void The_listing_is_in_ordinal_order_so_capitals_come_before_lower_case_whatever_the_culture()
    {
        var catalog = new SeriesCatalog();
        foreach (var line in new[] { "b x=1", "B x=1", "a x=1", "é x=1", "Z x=1", "a,k=2 x=1", "a,k=1 y=1", "a,k=1 x=1" }) catalog.Observe(Point(line), T0, T0);

        Assert.Equal(
            ["B|x", "Z|x", "a|x", "a|k=1,x", "a|k=1,y", "a|k=2,x", "b|x", "é|x"],
            catalog.List().Select(entry => $"{entry.Id.Measurement}|{(entry.Id.Tags.Length > 0 ? entry.Id.Tags + "," : "")}{entry.Id.Field}"));
    }

    [Fact]
    public void Observing_nothing_changes_nothing()
    {
        var catalog = new SeriesCatalog();

        catalog.Observe(new TelegrafPoint("m", [], "", [], null), T0, T0);

        Assert.Equal(0, catalog.Count);
    }
}
