using System.Text.Json;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// Which series a tag follows, as its binding document says it: <c>{ "measurement": "cpu", "tags": "cpu=cpu0,host=h", "field": "usage_idle" }</c>.
/// The tags are all of the series' tags, so the match is exact: a binding without <c>host</c> doesn't follow a series that has one.
/// They can be written in any order; <see cref="Series"/> has them sorted by key, the way a point's own are.
/// </summary>
internal sealed record TelegrafBinding(string Measurement, string Tags, string Field)
{
    public SeriesId Series => new(Measurement, Tags, Field);

    /// <summary>The binding as a document: what the tag editor shows and discovery proposes. The tags are left out when there are none.</summary>
    public Dictionary<string, object> ToDocument()
    {
        var document = new Dictionary<string, object> { ["measurement"] = Measurement };
        if (Tags.Length > 0) document["tags"] = Tags;
        document["field"] = Field;
        return document;
    }

    public static TelegrafBinding Of(SeriesId series) => new(series.Measurement, series.Tags, series.Field);

    /// <summary>Reads a binding document. The error is a sentence for the person who made the tag, and ends up as the tag's bad quality.</summary>
    public static (TelegrafBinding? Binding, string? Error) Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return (null, "The tag doesn't say which series it follows.");

        var measurement = Text(json, "measurement");
        if (measurement is null) return (null, "The tag needs a measurement, such as the name of an input plugin's output.");
        var field = Text(json, "field");
        if (field is null) return (null, "The tag needs a field: the name of one value of the measurement.");
        if (measurement.Length > LineProtocol.MaxNameLength || field.Length > LineProtocol.MaxNameLength)
            return (null, $"A name is longer than {LineProtocol.MaxNameLength} characters.");

        KeyValuePair<string, string>[] tags;
        if (json.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Object)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var property in tagsElement.EnumerateObject())
            {
                var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.GetRawText();
                if (property.Name.Length == 0 || value.Length == 0) return (null, $"Tag '{property.Name}' has no value.");
                pairs.Add(new(property.Name, value));
            }
            tags = TagSets.Sort(pairs);
        }
        else if (!TagSets.TryParse(Text(json, "tags", trim: false), out tags, out var error))
        {
            return (null, error);
        }

        return (new TelegrafBinding(measurement, TagSets.Canonical(tags), field), null);
    }

    private static string? Text(JsonElement json, string key, bool trim = true)
    {
        if (!json.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        if (trim) text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
