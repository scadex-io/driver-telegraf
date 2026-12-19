using System.Globalization;
using System.Text;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf;

/// <summary>What kind of value a field held. The agent decides it: <c>5i</c> is an integer, <c>5</c> a float.</summary>
internal enum FieldKind
{
    Float,
    Integer,
    Unsigned,
    Boolean,
    Text,
}

internal static class FieldKinds
{
    /// <summary>The words the catalog and the browse metadata show. They are part of the contract.</summary>
    public static string Wire(this FieldKind kind) => kind switch
    {
        FieldKind.Float => "float",
        FieldKind.Integer => "integer",
        FieldKind.Unsigned => "unsigned",
        FieldKind.Boolean => "boolean",
        FieldKind.Text => "string",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The tag data type a tag made from a field of this kind gets: the codes the tag editor lists.</summary>
    public static int TagDataType(this FieldKind kind) => kind switch
    {
        FieldKind.Float => 11,
        FieldKind.Integer => 8,
        FieldKind.Unsigned => 9,
        FieldKind.Boolean => 1,
        FieldKind.Text => 12,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string Article(this FieldKind kind) => kind switch
    {
        FieldKind.Float => "a float",
        FieldKind.Integer => "an integer",
        FieldKind.Unsigned => "an unsigned integer",
        FieldKind.Boolean => "a boolean",
        _ => "text",
    };
}

/// <summary>One field's value, without an object per number: <see cref="Bits"/> holds the double, the integer or the flag.</summary>
internal readonly record struct FieldValue(FieldKind Kind, long Bits, string? Text = null)
{
    /// <summary>The text of a string field that the catalog keeps. A longer one is cut: it is there to be looked at, not stored.</summary>
    public const int MaxShownText = 256;

    public static FieldValue Float(double value) => new(FieldKind.Float, BitConverter.DoubleToInt64Bits(value));
    public static FieldValue Integer(long value) => new(FieldKind.Integer, value);
    public static FieldValue Unsigned(ulong value) => new(FieldKind.Unsigned, unchecked((long)value));
    public static FieldValue Boolean(bool value) => new(FieldKind.Boolean, value ? 1 : 0);
    public static FieldValue String(string value) => new(FieldKind.Text, 0, value);

    public double AsDouble => Kind switch
    {
        FieldKind.Float => BitConverter.Int64BitsToDouble(Bits),
        FieldKind.Integer => Bits,
        FieldKind.Unsigned => (ulong)Bits,
        _ => double.NaN,
    };

    public long AsLong => Bits;
    public ulong AsUnsigned => unchecked((ulong)Bits);
    public bool AsBool => Bits != 0;

    public ScadexValue ToValue() => Kind switch
    {
        FieldKind.Float => ScadexValue.From(AsDouble),
        FieldKind.Integer => ScadexValue.From(Bits),
        FieldKind.Unsigned => ScadexValue.From(AsUnsigned),
        FieldKind.Boolean => ScadexValue.From(AsBool),
        _ => ScadexValue.From(Text ?? ""),
    };

    /// <summary>For the browse label and the metadata: a number as it was sent, a long string cut.</summary>
    public string Display() => Kind switch
    {
        FieldKind.Float => AsDouble.ToString("R", CultureInfo.InvariantCulture),
        FieldKind.Integer => Bits.ToString(CultureInfo.InvariantCulture),
        FieldKind.Unsigned => AsUnsigned.ToString(CultureInfo.InvariantCulture),
        FieldKind.Boolean => AsBool ? "true" : "false",
        _ => Text is { Length: > MaxShownText } text ? text[..MaxShownText] + "..." : Text ?? "",
    };

    /// <summary>For the series listing: a JSON number, boolean or string.</summary>
    public object ToJson() => Kind switch
    {
        FieldKind.Float => AsDouble,
        FieldKind.Integer => Bits,
        FieldKind.Unsigned => AsUnsigned,
        FieldKind.Boolean => AsBool,
        _ => Display(),
    };
}

/// <summary>
/// One line of line protocol or one Telegraf JSON metric: a measurement, a set of tags (sorted by key, as the series key
/// wants them), one or more fields, and when it was measured, or null when the sender didn't say.
/// </summary>
internal sealed record TelegrafPoint(
    string Measurement,
    IReadOnlyList<KeyValuePair<string, string>> Tags,
    string TagText,
    IReadOnlyList<KeyValuePair<string, FieldValue>> Fields,
    DateTimeOffset? Timestamp);

/// <param name="Line">Counted from 1, or 0 for a fault in the whole body.</param>
internal sealed record LineError(int Line, string Message);

/// <summary>What a body held: the points that could be read, and what was wrong with the rest. A bad line never stops the others.</summary>
internal sealed class ParseResult
{
    /// <summary>How many faults are kept. A body of garbage must not cost memory for each of its lines.</summary>
    public const int MaxKeptErrors = 20;

    public List<TelegrafPoint> Points { get; } = [];

    /// <summary>The first <see cref="MaxKeptErrors"/> faults, in the order they were found.</summary>
    public List<LineError> Errors { get; } = [];

    /// <summary>Every fault found, kept or not.</summary>
    public int ErrorCount { get; private set; }

    /// <summary>What the numbers in <see cref="Errors"/> count: a line of line protocol, or a metric of JSON.</summary>
    public string Unit { get; init; } = "line";

    public void AddError(int line, string message)
    {
        ErrorCount++;
        if (Errors.Count < MaxKeptErrors) Errors.Add(new LineError(line, message));
    }

    /// <summary>The first fault as a sentence for the caller: <c>line 3: field 'x' has no value</c>.</summary>
    public string? FirstError => Errors.Count == 0 ? null : Describe(Errors[0]);

    public string Describe(LineError error) => error.Line > 0 ? $"{Unit} {error.Line}: {error.Message}" : error.Message;
}

/// <summary>How a timestamp's number is counted. <c>precision</c> on the write request says which.</summary>
internal enum TimePrecision
{
    Nanoseconds,
    Microseconds,
    Milliseconds,
    Seconds,
}

internal static class TimePrecisions
{
    /// <summary>Reads <c>precision</c> of a write request: <c>ns</c>, <c>us</c>, <c>ms</c> or <c>s</c>; nothing means <c>ns</c>.</summary>
    public static bool TryParse(string? text, out TimePrecision precision)
    {
        switch (text?.Trim())
        {
            case null or "" or "ns": precision = TimePrecision.Nanoseconds; return true;
            case "us": precision = TimePrecision.Microseconds; return true;
            case "ms": precision = TimePrecision.Milliseconds; return true;
            case "s": precision = TimePrecision.Seconds; return true;
            default: precision = default; return false;
        }
    }

    /// <summary>The instant a timestamp of this precision names, or false when it is outside the years a date can hold.</summary>
    public static bool TryConvert(long value, TimePrecision precision, out DateTimeOffset at)
    {
        at = default;
        try
        {
            checked
            {
                var ticks = precision switch
                {
                    TimePrecision.Nanoseconds => value / 100,
                    TimePrecision.Microseconds => value * 10,
                    TimePrecision.Milliseconds => value * TimeSpan.TicksPerMillisecond,
                    _ => value * TimeSpan.TicksPerSecond,
                };
                return FromUnixTicks(ticks, out at);
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>Ticks of 100 ns since 1970.</summary>
    public static bool FromUnixTicks(long unixTicks, out DateTimeOffset at)
    {
        at = default;
        var absolute = DateTimeOffset.UnixEpoch.Ticks + unixTicks;
        if (unixTicks > DateTime.MaxValue.Ticks || unixTicks < -DateTimeOffset.UnixEpoch.Ticks || absolute < 0 || absolute > DateTime.MaxValue.Ticks) return false;
        at = new DateTimeOffset(absolute, TimeSpan.Zero);
        return true;
    }
}

/// <summary>
/// InfluxDB line protocol: <c>measurement[,tag=value...] field=value[,field=value...] [timestamp]</c>, a point to a line. Written
/// for a body someone else made, so it never throws on what it is given, a bad line costs the line and not the request, and what is
/// wrong is said in a sentence with the line it is on.
/// </summary>
internal static class LineProtocol
{
    /// <summary>The longest measurement, tag or field name, or tag value. A name is kept in the catalog, which must not grow without limit.</summary>
    public const int MaxNameLength = 512;

    public static ParseResult Parse(string text, TimePrecision precision = TimePrecision.Nanoseconds)
    {
        var result = new ParseResult();
        var length = text.Length;
        var position = length > 0 && text[0] == '﻿' ? 1 : 0;
        var line = 1;
        var counted = 0;

        while (position < length)
        {
            var start = position;
            while (start < length && text[start] is ' ' or '\t' or '\r') start++;
            if (start >= length) break;
            if (text[start] == '\n')
            {
                position = start + 1;
                continue;
            }
            // A line's number is where it starts: a string value can run over several lines.
            for (; counted < start; counted++)
                if (text[counted] == '\n') line++;
            if (text[start] == '#')
            {
                position = NextLine(text, start);
                continue;
            }

            var reader = new Reader(text, start);
            var point = reader.ReadPoint(precision);
            if (point is null)
            {
                result.AddError(line, reader.Error ?? "The line can't be read.");
                position = NextLine(text, start);
                continue;
            }
            result.Points.Add(point);
            position = reader.Position;
            if (position < length && text[position] == '\r') position++;
            if (position < length && text[position] == '\n') position++;
        }
        return result;
    }

    private static int NextLine(string text, int from)
    {
        var newline = text.IndexOf('\n', from);
        return newline < 0 ? text.Length : newline + 1;
    }

    private sealed class Reader(string text, int start)
    {
        private int _i = start;

        public string? Error { get; private set; }

        public int Position => _i;

        private bool AtEnd => _i >= text.Length || text[_i] == '\n' || (text[_i] == '\r' && (_i + 1 >= text.Length || text[_i + 1] == '\n'));

        private TelegrafPoint? Fail(string message)
        {
            Error = message;
            return null;
        }

        private bool Is(char c) => _i < text.Length && text[_i] == c;

        private void SkipSpaces()
        {
            while (_i < text.Length && text[_i] is ' ' or '\t') _i++;
        }

        /// <summary>
        /// Up to, not including, a character of <paramref name="stops"/> or the end of the line. A backslash before one of
        /// <paramref name="escapable"/> is taken away; before anything else it is an ordinary character, as InfluxDB reads it.
        /// </summary>
        private string ReadToken(string stops, string escapable)
        {
            var begin = _i;
            StringBuilder? built = null;
            while (!AtEnd)
            {
                var c = text[_i];
                if (c == '\\' && _i + 1 < text.Length && escapable.Contains(text[_i + 1]))
                {
                    built ??= new StringBuilder().Append(text, begin, _i - begin);
                    built.Append(text[_i + 1]);
                    _i += 2;
                    continue;
                }
                if (stops.Contains(c)) break;
                built?.Append(c);
                _i++;
            }
            return built?.ToString() ?? text.Substring(begin, _i - begin);
        }

        public TelegrafPoint? ReadPoint(TimePrecision precision)
        {
            var measurement = ReadToken(", ", ", ");
            if (measurement.Length == 0) return Fail("The measurement has no name.");
            if (measurement.Length > MaxNameLength) return Fail($"The measurement name is longer than {MaxNameLength} characters.");

            var tags = new List<KeyValuePair<string, string>>();
            if (Is(','))
            {
                _i++;
                while (true)
                {
                    var key = ReadToken("=, ", ",= ");
                    if (key.Length == 0) return Fail("A tag has no name.");
                    if (!Is('=')) return Fail($"Tag '{Cut(key)}' has no value.");
                    _i++;
                    var value = ReadToken(", ", ",= ");
                    if (value.Length == 0) return Fail($"Tag '{Cut(key)}' has no value.");
                    if (key.Length > MaxNameLength || value.Length > MaxNameLength) return Fail($"Tag '{Cut(key)}' is longer than {MaxNameLength} characters.");
                    tags.Add(new(key, value));
                    if (!Is(',')) break;
                    _i++;
                }
            }

            if (!Is(' ') && !Is('\t')) return Fail("The line has no fields: after the measurement and its tags come a space and the fields.");
            SkipSpaces();
            if (AtEnd) return Fail("The line has no fields.");

            var fields = new List<KeyValuePair<string, FieldValue>>();
            while (true)
            {
                var key = ReadToken("=, ", ",= ");
                if (key.Length == 0) return Fail("A field has no name.");
                if (key.Length > MaxNameLength) return Fail($"Field '{Cut(key)}' has a name longer than {MaxNameLength} characters.");
                if (!Is('=')) return Fail($"Field '{Cut(key)}' has no value.");
                _i++;
                FieldValue value;
                if (Is('"'))
                {
                    var quoted = ReadQuoted();
                    if (quoted is null) return Fail($"The text of field '{Cut(key)}' never ends: it is missing its closing quote.");
                    if (!AtEnd && !Is(',') && !Is(' ') && !Is('\t')) return Fail($"Field '{Cut(key)}': unexpected '{text[_i]}' after its text.");
                    value = FieldValue.String(quoted);
                }
                else
                {
                    var token = ReadToken(", \t", "");
                    if (!TryReadValue(token, out value, out var problem)) return Fail($"Field '{Cut(key)}': {problem}");
                }
                fields.Add(new(key, value));
                if (!Is(',')) break;
                _i++;
            }

            DateTimeOffset? timestamp = null;
            SkipSpaces();
            if (!AtEnd)
            {
                var token = ReadToken(" \t", "");
                if (!long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                    return Fail($"'{Cut(token)}' is not a timestamp: it is a whole number of {PrecisionWord(precision)} since 1970.");
                if (!TimePrecisions.TryConvert(number, precision, out var at))
                    return Fail($"The timestamp {number} is outside the years that can be stored: check the precision, which is {PrecisionWord(precision)}.");
                timestamp = at;
                SkipSpaces();
                if (!AtEnd) return Fail("There is something after the timestamp.");
            }

            var sorted = TagSets.Sort(tags);
            return new TelegrafPoint(measurement, sorted, TagSets.Canonical(sorted), fields, timestamp);
        }

        /// <summary>A quoted string, from its opening quote. Only <c>\"</c> and <c>\\</c> are escapes, and it may hold line breaks.</summary>
        private string? ReadQuoted()
        {
            _i++;
            var built = new StringBuilder();
            while (_i < text.Length)
            {
                var c = text[_i];
                if (c == '\\' && _i + 1 < text.Length && text[_i + 1] is '"' or '\\')
                {
                    built.Append(text[_i + 1]);
                    _i += 2;
                    continue;
                }
                if (c == '"')
                {
                    _i++;
                    return built.ToString();
                }
                built.Append(c);
                _i++;
            }
            return null;
        }

        private static bool TryReadValue(string token, out FieldValue value, out string problem)
        {
            value = default;
            problem = "";
            if (token.Length == 0)
            {
                problem = "it has no value.";
                return false;
            }
            switch (token)
            {
                case "t" or "T" or "true" or "True" or "TRUE":
                    value = FieldValue.Boolean(true);
                    return true;
                case "f" or "F" or "false" or "False" or "FALSE":
                    value = FieldValue.Boolean(false);
                    return true;
            }

            var last = token[^1];
            if (last == 'i' && token.Length > 1)
            {
                if (long.TryParse(token.AsSpan(0, token.Length - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed))
                {
                    value = FieldValue.Integer(signed);
                    return true;
                }
                problem = $"'{Cut(token)}' is not a whole number that fits in 64 bits.";
                return false;
            }
            if (last == 'u' && token.Length > 1)
            {
                if (ulong.TryParse(token.AsSpan(0, token.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned))
                {
                    value = FieldValue.Unsigned(unsigned);
                    return true;
                }
                problem = $"'{Cut(token)}' is not an unsigned whole number that fits in 64 bits.";
                return false;
            }

            // .NET would also read "Infinity", "NaN" and thousands separators: only plain numbers are numbers here.
            var plain = false;
            foreach (var c in token)
            {
                if (char.IsAsciiDigit(c)) plain = true;
                else if (c is not ('.' or 'e' or 'E' or '+' or '-'))
                {
                    plain = false;
                    break;
                }
            }
            if (plain && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                if (!double.IsFinite(number))
                {
                    problem = $"'{Cut(token)}' is too large for a number.";
                    return false;
                }
                value = FieldValue.Float(number);
                return true;
            }
            problem = $"'{Cut(token)}' is not a number, true or false, or text in double quotes.";
            return false;
        }

        private static string Cut(string text) => text.Length <= 40 ? text : text[..40] + "...";

        private static string PrecisionWord(TimePrecision precision) => precision switch
        {
            TimePrecision.Microseconds => "microseconds",
            TimePrecision.Milliseconds => "milliseconds",
            TimePrecision.Seconds => "seconds",
            _ => "nanoseconds",
        };
    }
}
