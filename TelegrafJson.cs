using System.Text.Json;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// What Telegraf's JSON serializer writes: <c>{"metrics":[{"name":"mem","tags":{"host":"h"},"fields":{"used":1},"timestamp":1700000000}]}</c>
/// with <c>use_batch_format</c>, or one metric alone (<c>{"fields":{...},"name":"mem","tags":{...},"timestamp":...}</c>) without it,
/// possibly several of them one after another. A list of metrics at the top is read too.
/// <para>
/// The timestamp is in <b>seconds</b>, which is what Telegraf writes unless <c>json_timestamp_units</c> says otherwise. A number
/// in milliseconds or finer is far outside the years that can be stored, so it is refused with a sentence that says what to set,
/// and is never taken for a date in the year 50000. JSON has one kind of number, so every number is a float; send line protocol
/// to keep integers.
/// </para>
/// </summary>
internal static class TelegrafJson
{
    /// <summary>The last second of the year 9999.</summary>
    private const long MaxSeconds = 253_402_300_799;

    public static ParseResult Parse(ReadOnlySpan<byte> utf8)
    {
        var result = new ParseResult { Unit = "metric" };
        var index = 0;
        // A byte order mark in front is skipped, as line protocol skips it: the write route looks past it to see what kind of body this is.
        ReadOnlySpan<byte> byteOrderMark = [0xEF, 0xBB, 0xBF];
        if (utf8.StartsWith(byteOrderMark)) utf8 = utf8[3..];
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
            {
                AllowMultipleValues = true,
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            while (reader.Read())
            {
                using var document = JsonDocument.ParseValue(ref reader);
                Read(document.RootElement, result, ref index);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // What came before the fault was read: the rest of the body is not.
            result.AddError(0, $"The body is not valid JSON: {ex.Message}");
        }
        return result;
    }

    private static void Read(JsonElement element, ParseResult result, ref int index)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Read(item, result, ref index);
                break;
            case JsonValueKind.Object when element.TryGetProperty("metrics", out var metrics) && metrics.ValueKind == JsonValueKind.Array:
                foreach (var metric in metrics.EnumerateArray()) Metric(metric, result, ++index);
                break;
            case JsonValueKind.Object:
                Metric(element, result, ++index);
                break;
            default:
                result.AddError(++index, "Expected an object with a name and fields.");
                break;
        }
    }

    private static void Metric(JsonElement metric, ParseResult result, int number)
    {
        if (metric.ValueKind != JsonValueKind.Object)
        {
            result.AddError(number, "Expected an object with a name and fields.");
            return;
        }

        if (!metric.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(nameElement.GetString()))
        {
            result.AddError(number, "It has no name.");
            return;
        }
        var name = nameElement.GetString()!;
        if (name.Length > LineProtocol.MaxNameLength)
        {
            result.AddError(number, $"The name is longer than {LineProtocol.MaxNameLength} characters.");
            return;
        }

        var tags = new List<KeyValuePair<string, string>>();
        if (metric.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind != JsonValueKind.Null)
        {
            if (tagsElement.ValueKind != JsonValueKind.Object)
            {
                result.AddError(number, "Its tags are not an object.");
                return;
            }
            foreach (var tag in tagsElement.EnumerateObject())
            {
                var value = tag.Value.ValueKind switch
                {
                    JsonValueKind.String => tag.Value.GetString() ?? "",
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => tag.Value.GetRawText(),
                    _ => "",
                };
                if (tag.Name.Length == 0 || value.Length == 0)
                {
                    result.AddError(number, $"Tag '{tag.Name}' has no value.");
                    return;
                }
                if (tag.Name.Length > LineProtocol.MaxNameLength || value.Length > LineProtocol.MaxNameLength)
                {
                    result.AddError(number, $"Tag '{tag.Name}' is longer than {LineProtocol.MaxNameLength} characters.");
                    return;
                }
                tags.Add(new(tag.Name, value));
            }
        }

        if (!metric.TryGetProperty("fields", out var fieldsElement) || fieldsElement.ValueKind != JsonValueKind.Object)
        {
            result.AddError(number, "It has no fields.");
            return;
        }
        var fields = new List<KeyValuePair<string, FieldValue>>();
        foreach (var field in fieldsElement.EnumerateObject())
        {
            if (field.Name.Length == 0 || field.Name.Length > LineProtocol.MaxNameLength)
            {
                result.AddError(number, field.Name.Length == 0 ? "A field has no name." : $"Field '{field.Name[..40]}...' has a name longer than {LineProtocol.MaxNameLength} characters.");
                return;
            }
            switch (field.Value.ValueKind)
            {
                case JsonValueKind.Number:
                    // JSON can't say 5 from 5.0: both are the same number, so every number is a float. 1e999 reads as infinity,
                    // which no tag can hold and the series listing can't write, so it is refused like line protocol refuses it.
                    var value = field.Value.GetDouble();
                    if (!double.IsFinite(value))
                    {
                        result.AddError(number, $"Field '{field.Name}' is too large for a number.");
                        return;
                    }
                    fields.Add(new(field.Name, FieldValue.Float(value)));
                    break;
                case JsonValueKind.True:
                    fields.Add(new(field.Name, FieldValue.Boolean(true)));
                    break;
                case JsonValueKind.False:
                    fields.Add(new(field.Name, FieldValue.Boolean(false)));
                    break;
                case JsonValueKind.String:
                    fields.Add(new(field.Name, FieldValue.String(field.Value.GetString() ?? "")));
                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    result.AddError(number, $"Field '{field.Name}' is not a number, true or false, or text.");
                    return;
            }
        }
        if (fields.Count == 0)
        {
            result.AddError(number, "It has no fields with a value.");
            return;
        }

        DateTimeOffset? timestamp = null;
        if (metric.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind != JsonValueKind.Null)
        {
            if (stamp.ValueKind != JsonValueKind.Number || !TryReadSeconds(stamp, out var at))
            {
                result.AddError(number, "The timestamp has to be a number of seconds since 1970. For anything finer, set json_timestamp_units = \"1s\" in the Telegraf output, or send line protocol.");
                return;
            }
            timestamp = at;
        }

        var sorted = TagSets.Sort(tags);
        result.Points.Add(new TelegrafPoint(name, sorted, TagSets.Canonical(sorted), fields, timestamp));
    }

    private static bool TryReadSeconds(JsonElement number, out DateTimeOffset at)
    {
        at = default;
        if (number.TryGetInt64(out var whole))
            return whole is >= 0 and <= MaxSeconds && TimePrecisions.TryConvert(whole, TimePrecision.Seconds, out at);
        var seconds = number.GetDouble();
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > MaxSeconds) return false;
        return TimePrecisions.FromUnixTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond), out at);
    }
}
