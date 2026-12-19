using System.Text.Json;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>A connection's configuration: what a form may send for it, what is accepted, and the sentence for each thing that is not. No gateway needed.</summary>
public sealed class ConnectionConfigTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static TelegrafConnectionConfig From(string configuration, string name = "Plant", TelegrafConnectionConfig? current = null) =>
        TelegrafConnectionConfig.From("id", name, true, T0, T0.AddHours(1), Json(configuration), current);

    // ---- validate ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(86_400)]
    public void A_stale_limit_of_nothing_or_up_to_a_day_is_valid(int seconds)
    {
        TelegrafTestHelpers.AgentConfig(seconds).Validate();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(86_401)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void A_stale_limit_below_nothing_or_over_a_day_is_refused_with_the_range(int seconds)
    {
        var error = Assert.Throws<ArgumentException>(() => TelegrafTestHelpers.AgentConfig(seconds).Validate());

        Assert.Equal("Stale after is 0 (never) or 1 to 86400 seconds.", error.Message);
        Assert.Equal(86_400, TelegrafConnectionConfig.MaxStaleAfterSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t  ")]
    public void A_name_that_is_empty_or_only_blank_is_refused(string name)
    {
        Assert.Equal("The connection needs a name.", Assert.Throws<ArgumentException>(() => TelegrafTestHelpers.AgentConfig(name: name).Validate()).Message);
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("two\r\nlines")]
    [InlineData("tab\there")]
    [InlineData("nul\0here")]
    [InlineData("del\u007fhere")]
    [InlineData("c1\u0085here")]
    [InlineData("escape\u001b[0mhere")]
    public void A_name_with_a_control_character_is_refused_because_it_is_written_into_the_configuration_people_paste(string name)
    {
        Assert.Contains("control character", Assert.Throws<ArgumentException>(() => TelegrafTestHelpers.AgentConfig(name: name).Validate()).Message);
    }

    [Theory]
    [InlineData("Plant agent")]
    [InlineData("Boiler \"A\" room")]
    [InlineData("é中😀")]
    [InlineData("a,b=c#d")]
    [InlineData("  padded  ")]
    public void A_name_may_hold_anything_that_is_not_a_control_character(string name)
    {
        TelegrafTestHelpers.AgentConfig(name: name).Validate();
    }

    [Fact]
    public void A_configuration_that_is_made_says_sixty_seconds_until_told_otherwise()
    {
        var config = new TelegrafConnectionConfig("id", "n", true, T0, T0);

        Assert.Equal(60, config.StaleAfterSeconds);
    }

    // ---- made from a form ----

    [Fact]
    public void The_fields_of_a_connection_are_kept_and_the_name_is_trimmed()
    {
        var config = TelegrafConnectionConfig.From("id-1", "  Plant  ", false, T0, T0.AddHours(1), Json("""{"staleAfterSeconds":30}"""), null);

        Assert.Equal(new TelegrafConnectionConfig("id-1", "Plant", false, T0, T0.AddHours(1), 30), config);
    }

    [Fact]
    public void A_name_that_is_missing_is_an_empty_one_which_validate_then_refuses()
    {
        var config = TelegrafConnectionConfig.From("id", null!, true, T0, T0, Json("{}"), null);

        Assert.Equal("", config.Name);
        Assert.Throws<ArgumentException>(config.Validate);
    }

    [Theory]
    [InlineData("""{"staleAfterSeconds":30}""", 30)]
    [InlineData("""{"staleAfterSeconds":0}""", 0)]
    [InlineData("""{"staleAfterSeconds":-5}""", -5)]
    [InlineData("""{"staleAfterSeconds":2147483647}""", int.MaxValue)]
    [InlineData("""{"staleAfterSeconds":"120"}""", 120)]
    [InlineData("""{"staleAfterSeconds":"+7"}""", 7)]
    [InlineData("""{"staleAfterSeconds":"-1"}""", -1)]
    [InlineData("""{"staleAfterSeconds":"0"}""", 0)]
    public void The_stale_limit_arrives_as_a_number_or_as_text_the_way_a_form_sends_it(string configuration, int expected)
    {
        Assert.Equal(expected, From(configuration).StaleAfterSeconds);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"other":1}""")]
    [InlineData("""{"staleAfterSeconds":null}""")]
    [InlineData("""{"staleAfterSeconds":""}""")]
    [InlineData("""{"staleAfterSeconds":"   "}""")]
    [InlineData("""5""")]
    [InlineData("""null""")]
    [InlineData("""[]""")]
    [InlineData("\"text\"")]
    public void A_stale_limit_that_is_not_there_is_the_default_for_a_new_connection_and_what_it_had_for_an_old_one(string configuration)
    {
        var old = TelegrafTestHelpers.AgentConfig(staleAfterSeconds: 90);

        Assert.Equal(60, From(configuration).StaleAfterSeconds);
        Assert.Equal(90, From(configuration, current: old).StaleAfterSeconds);
    }

    [Fact]
    public void A_configuration_that_was_left_out_altogether_is_one_with_nothing_in_it()
    {
        var old = TelegrafTestHelpers.AgentConfig(staleAfterSeconds: 90);

        Assert.Equal(90, TelegrafConnectionConfig.From("id", "n", true, T0, T0, default, old).StaleAfterSeconds);
        Assert.Equal(60, TelegrafConnectionConfig.From("id", "n", true, T0, T0, default, null).StaleAfterSeconds);
    }

    [Theory]
    [InlineData("""{"staleAfterSeconds":1.5}""")]
    [InlineData("""{"staleAfterSeconds":3000000000}""")]
    [InlineData("""{"staleAfterSeconds":-3000000000}""")]
    [InlineData("""{"staleAfterSeconds":"1.5"}""")]
    [InlineData("""{"staleAfterSeconds":"1e2"}""")]
    [InlineData("""{"staleAfterSeconds":"soon"}""")]
    [InlineData("""{"staleAfterSeconds":" 12"}""")]
    [InlineData("""{"staleAfterSeconds":"12 "}""")]
    [InlineData("""{"staleAfterSeconds":"3000000000"}""")]
    [InlineData("""{"staleAfterSeconds":true}""")]
    [InlineData("""{"staleAfterSeconds":false}""")]
    [InlineData("""{"staleAfterSeconds":[30]}""")]
    [InlineData("""{"staleAfterSeconds":{"a":1}}""")]
    public void A_stale_limit_that_is_not_a_whole_number_is_refused_with_the_name_of_the_field(string configuration)
    {
        var error = Assert.Throws<ArgumentException>(() => From(configuration));

        Assert.Equal("'staleAfterSeconds' has to be a whole number.", error.Message);
    }

    [Fact]
    public void The_field_name_is_spelled_exactly_as_the_form_sends_it()
    {
        Assert.Equal(60, From("""{"StaleAfterSeconds":5}""").StaleAfterSeconds);
        Assert.Equal(60, From("""{"stale_after_seconds":5}""").StaleAfterSeconds);
    }

    [Fact]
    public void A_connection_is_stored_and_read_back_as_the_same_document()
    {
        var config = new TelegrafConnectionConfig("id", "Plant", true, T0, T0.AddSeconds(1), 45);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var json = JsonSerializer.Serialize(config, options);
        var back = JsonSerializer.Deserialize<TelegrafConnectionConfig>(json, options);

        Assert.Equal(config, back);
        Assert.Contains("\"staleAfterSeconds\":45", json);
        Assert.DoesNotContain("url", json);
    }

    [Fact]
    public void A_stored_connection_from_before_the_stale_limit_existed_reads_as_sixty_seconds()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var back = JsonSerializer.Deserialize<TelegrafConnectionConfig>(
            """{"id":"x","name":"Old","enabled":true,"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}""", options);

        Assert.Equal(60, back!.StaleAfterSeconds);
    }
}
