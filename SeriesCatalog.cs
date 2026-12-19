using System.Text;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// A series is one field of one tag set of one measurement: <c>cpu</c>, <c>cpu=cpu0,host=h</c>, <c>usage_idle</c>. The tag text is
/// canonical (sorted by key, escaped), so the same series always has the same id, whatever order its tags were sent in.
/// </summary>
internal readonly record struct SeriesId(string Measurement, string Tags, string Field)
{
    /// <summary>For logs and the series listing: <c>cpu|cpu=cpu0,host=h|usage_idle</c>. Not parsed back, so a name holding a bar is no problem.</summary>
    public string Key => $"{Measurement}|{Tags}|{Field}";
}

/// <summary>A tag set, as the series id and the binding both spell it.</summary>
internal static class TagSets
{
    public static readonly KeyValuePair<string, string>[] None = [];

    /// <summary>Tags sorted by key. A key given twice keeps its last value, as InfluxDB does.</summary>
    public static KeyValuePair<string, string>[] Sort(IReadOnlyList<KeyValuePair<string, string>> tags)
    {
        if (tags.Count == 0) return None;
        if (tags.Count == 1) return [tags[0]];
        var byKey = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in tags) byKey[key] = value;
        return [.. byKey];
    }

    /// <summary>
    /// <c>cpu=cpu0,host=h</c>: sorted, with a backslash, a comma, an equals sign and a space written <c>\\</c>, <c>\,</c>, <c>\=</c>
    /// and <c>\ </c> so that the text can be read back. Empty for no tags.
    /// </summary>
    public static string Canonical(IReadOnlyList<KeyValuePair<string, string>> sorted)
    {
        if (sorted.Count == 0) return "";
        var text = new StringBuilder();
        foreach (var (key, value) in sorted)
        {
            if (text.Length > 0) text.Append(',');
            Escape(text, key);
            text.Append('=');
            Escape(text, value);
        }
        return text.ToString();
    }

    private static void Escape(StringBuilder into, string text)
    {
        foreach (var c in text)
        {
            if (c is '\\' or ',' or '=' or ' ') into.Append('\\');
            into.Append(c);
        }
    }

    /// <summary>For people: <c>cpu=cpu0, host=h</c>, or "no tags".</summary>
    public static string Label(IReadOnlyList<KeyValuePair<string, string>> tags) =>
        tags.Count == 0 ? "no tags" : string.Join(", ", tags.Select(tag => $"{tag.Key}={tag.Value}"));

    /// <summary>
    /// Reads the tags of a binding: <c>host=h,cpu=cpu0</c>. A space around a name or value is ignored unless it is escaped
    /// (<c>\ </c>); a backslash, comma or equals sign in a name or value is escaped the same way. Empty is no tags.
    /// </summary>
    public static bool TryParse(string? text, out KeyValuePair<string, string>[] sorted, out string? error)
    {
        sorted = None;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return true;

        var pairs = new List<KeyValuePair<string, string>>();
        var key = new Piece();
        var value = new Piece();
        var piece = key;
        var seenEquals = false;
        string? failure = null;

        void Finish()
        {
            if (!seenEquals)
            {
                // A stray comma at the end is no tag; anything else with no equals sign is a mistake.
                if (!key.IsBlank) failure = $"'{key.Text()}' has no value: write it as name=value.";
                return;
            }
            var name = key.Text();
            var content = value.Text();
            if (name.Length == 0) failure = $"A tag has a value ('{content}') but no name.";
            else if (content.Length == 0) failure = $"Tag '{name}' has no value.";
            else if (pairs.Any(pair => pair.Key == name)) failure = $"Tag '{name}' is given twice.";
            else pairs.Add(new(name, content));
            key = new Piece();
            value = new Piece();
            piece = key;
            seenEquals = false;
        }

        for (var i = 0; i < text.Length && failure is null; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] is '\\' or ',' or '=' or ' ')
            {
                piece.Add(text[i + 1], escaped: true);
                i++;
            }
            else if (c == ',')
            {
                Finish();
            }
            else if (c == '=' && !seenEquals)
            {
                seenEquals = true;
                piece = value;
            }
            else
            {
                piece.Add(c, escaped: false);
            }
        }
        if (failure is null) Finish();
        if (failure is null && pairs.Any(pair => pair.Key.Length > LineProtocol.MaxNameLength || pair.Value.Length > LineProtocol.MaxNameLength))
            failure = $"A tag name or value is longer than {LineProtocol.MaxNameLength} characters.";
        if (failure is not null)
        {
            error = failure;
            return false;
        }
        sorted = Sort(pairs);
        return true;
    }

    /// <summary>Text with a flag per character for "this was escaped", so only unescaped spaces at the ends are trimmed.</summary>
    private sealed class Piece
    {
        private readonly List<(char Char, bool Escaped)> _chars = [];

        public void Add(char c, bool escaped) => _chars.Add((c, escaped));

        public bool IsBlank => _chars.All(entry => !entry.Escaped && entry.Char == ' ');

        public string Text()
        {
            var start = 0;
            var end = _chars.Count;
            while (start < end && !_chars[start].Escaped && _chars[start].Char == ' ') start++;
            while (end > start && !_chars[end - 1].Escaped && _chars[end - 1].Char == ' ') end--;
            var text = new StringBuilder(end - start);
            for (var i = start; i < end; i++) text.Append(_chars[i].Char);
            return text.ToString();
        }
    }
}

/// <summary>What the catalog knows of one series.</summary>
internal sealed record SeriesEntry(
    SeriesId Id,
    IReadOnlyList<KeyValuePair<string, string>> Tags,
    FieldValue Last,
    DateTimeOffset PointTime,
    DateTimeOffset LastSeen,
    long Points)
{
    public FieldKind Kind => Last.Kind;
}

/// <summary>
/// The series an agent has sent, for browsing and for making tags from. It is bounded: when it is full the series seen least
/// recently is forgotten, so an agent that makes up names (a container per series) can't grow it without limit. Safe to use from
/// any thread.
/// </summary>
internal sealed class SeriesCatalog(int capacity = SeriesCatalog.DefaultCapacity)
{
    public const int DefaultCapacity = 5000;

    private sealed class Node(SeriesId id, IReadOnlyList<KeyValuePair<string, string>> tags)
    {
        public SeriesId Id { get; } = id;
        public IReadOnlyList<KeyValuePair<string, string>> Tags { get; } = tags;
        public FieldValue Last;
        public DateTimeOffset PointTime;
        public DateTimeOffset LastSeen;
        public long Points;
    }

    private readonly object _gate = new();
    private readonly Dictionary<SeriesId, LinkedListNode<Node>> _byId = [];
    // Most recently seen first.
    private readonly LinkedList<Node> _recent = new();
    private long _evicted;

    public int Capacity { get; } = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    public int Count
    {
        get { lock (_gate) return _byId.Count; }
    }

    /// <summary>How many series were forgotten to make room.</summary>
    public long Evicted
    {
        get { lock (_gate) return _evicted; }
    }

    /// <summary>
    /// Notes every field of a point. The last value is the one whose point was measured last, so a back-filled older point doesn't
    /// replace a newer value; when the series was last seen is always now.
    /// </summary>
    public void Observe(TelegrafPoint point, DateTimeOffset pointTime, DateTimeOffset seenAt)
    {
        lock (_gate)
        {
            foreach (var (field, value) in point.Fields)
            {
                var id = new SeriesId(point.Measurement, point.TagText, field);
                if (_byId.TryGetValue(id, out var existing))
                {
                    var node = existing.Value;
                    node.LastSeen = seenAt;
                    node.Points++;
                    if (pointTime >= node.PointTime)
                    {
                        node.Last = value;
                        node.PointTime = pointTime;
                    }
                    if (existing != _recent.First)
                    {
                        _recent.Remove(existing);
                        _recent.AddFirst(existing);
                    }
                    continue;
                }

                var created = new Node(id, point.Tags) { Last = value, PointTime = pointTime, LastSeen = seenAt, Points = 1 };
                _byId[id] = _recent.AddFirst(created);
                if (_byId.Count > Capacity)
                {
                    var oldest = _recent.Last!;
                    _recent.RemoveLast();
                    _byId.Remove(oldest.Value.Id);
                    _evicted++;
                }
            }
        }
    }

    public bool TryGet(SeriesId id, out SeriesEntry entry)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out var node))
            {
                entry = Snapshot(node.Value);
                return true;
            }
        }
        entry = null!;
        return false;
    }

    /// <summary>Every series, ordered by measurement, then tags, then field.</summary>
    public IReadOnlyList<SeriesEntry> List()
    {
        List<SeriesEntry> all;
        lock (_gate) all = _byId.Values.Select(node => Snapshot(node.Value)).ToList();
        all.Sort((a, b) =>
        {
            var byMeasurement = string.CompareOrdinal(a.Id.Measurement, b.Id.Measurement);
            if (byMeasurement != 0) return byMeasurement;
            var byTags = string.CompareOrdinal(a.Id.Tags, b.Id.Tags);
            return byTags != 0 ? byTags : string.CompareOrdinal(a.Id.Field, b.Id.Field);
        });
        return all;
    }

    private static SeriesEntry Snapshot(Node node) => new(node.Id, node.Tags, node.Last, node.PointTime, node.LastSeen, node.Points);
}
