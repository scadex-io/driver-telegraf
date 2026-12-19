using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// One connection: the agents that push to it. Nothing here connects to anything. A request brings points, the link notes every
/// series in its catalog, and the series that tags are bound to are queued and published in batches, in the order they arrived,
/// except that a point older than the last one published for a tag is dropped (the runtime keeps whatever arrives last, so a
/// back-filled point must never replace a newer value).
/// </summary>
internal sealed class TelegrafLink : IAsyncDisposable
{
    internal const int QueueCapacity = 16_384;
    private const int MaxPublishBatch = 256;
    private static readonly TimeSpan MaxFuture = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(1);

    /// <summary>A tag that follows a series. What the publisher knows of it is only touched by the publisher.</summary>
    internal sealed class BoundTag
    {
        public required string PublicId { get; init; }
        public SeriesId Series { get; init; }
        /// <summary>The tag's data type code, or 0 for none, which takes whatever comes. Set by a refresh, read by the publisher.</summary>
        public int DataType;
        /// <summary>Its binding couldn't be read, so it follows no series. It reads bad with the reason and is never marked stale over it.</summary>
        public bool Broken => Series.Field is null;
        /// <summary>When the last point published for the tag was measured, in ticks.</summary>
        public long LastTicks = long.MinValue;
        public ScadexValue? LastValue;
    }

    /// <param name="BadDetail">Set for a mark (the tag keeps its last value and reads bad for this reason), not for a value.</param>
    /// <param name="Reseed">A value the link is giving the tag again (it was just bound, or restarted), which is not out of order.</param>
    private readonly record struct Sample(BoundTag Tag, FieldValue Value, DateTimeOffset At, string? BadDetail = null, bool Reseed = false);

    private readonly ITagRuntime _tags;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly Channel<Sample> _samples;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refreshes = new(1, 1);
    private readonly object _stateGate = new();
    private readonly DateTimeOffset _startedAt;
    private volatile TelegrafConnectionConfig _config;
    private volatile Dictionary<SeriesId, BoundTag[]> _map = [];
    private volatile BoundTag[] _bound = [];
    private Dictionary<string, BoundTag> _boundById = new(StringComparer.Ordinal);
    private volatile bool _refreshNeeded = true;
    private AgentState _state = AgentState.Waiting;
    private long _lastReceivedTicks = long.MinValue;
    private long _points;
    private long _rejected;
    private long _dropped;
    private long _outOfOrder;
    private long _clamped;
    private int _disposed;
    private Task? _publisher;
    private Task? _watchdog;

    public TelegrafLink(TelegrafConnectionConfig config, ITagRuntime tags, ILogger log, TimeProvider? time = null)
    {
        _config = config;
        _tags = tags;
        _log = log;
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetUtcNow();
        StateChangedAt = _startedAt;
        _samples = Channel.CreateBounded<Sample>(
            new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
    }

    public TelegrafConnectionConfig Config => _config;
    public SeriesCatalog Catalog { get; } = new();
    public ConnectionMeter Meter { get; } = new();
    public int TagCount => _bound.Length;
    public IReadOnlyCollection<string> BoundTagIds => _bound.Select(tag => tag.PublicId).ToHashSet(StringComparer.Ordinal);

    /// <summary>Lines and metrics that came in and could be read.</summary>
    public long PointsReceived => Interlocked.Read(ref _points);

    /// <summary>Lines and metrics that came in and could not be read.</summary>
    public long RejectedLines => Interlocked.Read(ref _rejected);

    /// <summary>Samples thrown away because the queue was full, oldest first.</summary>
    public long DroppedSamples => Interlocked.Read(ref _dropped);

    /// <summary>Samples thrown away for being older than the last one published for their tag.</summary>
    public long OutOfOrder => Interlocked.Read(ref _outOfOrder);

    /// <summary>Points stamped more than a minute ahead, which were given the time they arrived.</summary>
    public long FutureClamped => Interlocked.Read(ref _clamped);

    public DateTimeOffset StateChangedAt { get; private set; }

    public DateTimeOffset? LastReceivedAt => Interlocked.Read(ref _lastReceivedTicks) is var ticks && ticks != long.MinValue ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>What the link last saw: waiting, receiving, stale or stopped. Call <see cref="CheckState"/> for what it is now.</summary>
    public AgentState State
    {
        get { lock (_stateGate) return _state; }
    }

    public bool Connected => CheckState() == AgentState.Receiving;

    /// <summary>Why the connection reads as down, or null while it is waiting or receiving.</summary>
    public string? LastError => CheckState() == AgentState.Stale ? StaleDetail(_config) : null;

    /// <summary>A rename or a new stale limit takes effect at once: there is no link to drop and no tag to mark.</summary>
    public void UpdateConfig(TelegrafConnectionConfig config)
    {
        _config = config;
        CheckState();
    }

    public void Start()
    {
        _publisher = Task.Run(() => PublishSamplesAsync(_stop.Token));
        _watchdog = Task.Run(() => WatchAsync(_stop.Token));
    }

    private static string StaleDetail(TelegrafConnectionConfig config) => $"No data from the agent for {config.StaleAfterSeconds.ToString(CultureInfo.InvariantCulture)} s";

    /// <summary>
    /// Takes the points of one request: the series are noted, and the ones tags follow are queued. Quick, because the request is
    /// answered when this returns, not when the values are published.
    /// </summary>
    public void Ingest(IReadOnlyList<TelegrafPoint> points, int rejected = 0)
    {
        if (rejected > 0) Interlocked.Add(ref _rejected, rejected);
        if (points.Count == 0) return;

        var now = _time.GetUtcNow();
        var map = _map;
        foreach (var point in points)
        {
            var at = point.Timestamp ?? now;
            if (at - now > MaxFuture)
            {
                at = now;
                Interlocked.Increment(ref _clamped);
            }
            Catalog.Observe(point, at, now);
            Meter.Message();
            if (map.Count == 0) continue;
            foreach (var (field, value) in point.Fields)
            {
                if (!map.TryGetValue(new SeriesId(point.Measurement, point.TagText, field), out var tags)) continue;
                foreach (var tag in tags) _samples.Writer.TryWrite(new Sample(tag, value, at));
            }
        }
        Interlocked.Add(ref _points, points.Count);
        Interlocked.Exchange(ref _lastReceivedTicks, now.UtcTicks);
        CheckState(now);
    }

    /// <summary>
    /// Works out the state from the clock and the last data, and moves to it. Going stale marks every bound tag bad, once, queued
    /// with the live values so that a backlog can't land after it and read as good again.
    /// </summary>
    public AgentState CheckState(DateTimeOffset? at = null)
    {
        var now = at ?? _time.GetUtcNow();
        AgentState from, to;
        TelegrafConnectionConfig config;
        lock (_stateGate)
        {
            from = _state;
            if (from == AgentState.Stopped) return from;
            config = _config;
            var ticks = Interlocked.Read(ref _lastReceivedTicks);
            to = AgentStates.Of(_startedAt, ticks == long.MinValue ? null : new DateTimeOffset(ticks, TimeSpan.Zero), config.StaleAfterSeconds, now);
            if (to == from || !AgentStates.CanMove(from, to)) return from;
            _state = to;
            StateChangedAt = now;
        }
        _log.Log(AgentStates.LevelOf(from, to), "Telegraf connection {Name}: {From} -> {To}", config.Name, from.Wire(), to.Wire());
        if (to == AgentState.Stale) MarkAll(StaleDetail(config), now);
        return to;
    }

    private void MarkAll(string detail, DateTimeOffset at)
    {
        foreach (var tag in _bound)
        {
            if (!tag.Broken) _samples.Writer.TryWrite(new Sample(tag, default, at, detail));
        }
    }

    /// <summary>
    /// Re-reads this connection's tags and the series they follow. Never throws: a failure is tried again by the watchdog, because the
    /// change that asked for it has already been committed. A tag that is new here, or named in <paramref name="restart"/>, is given
    /// the value the agent last sent for its series, so it doesn't have to wait for the next one.
    /// </summary>
    public async Task RefreshBindingsAsync(CancellationToken ct, IReadOnlyCollection<string>? restart = null)
    {
        _refreshNeeded = true;
        try
        {
            await _refreshes.WaitAsync(ct);
            try
            {
                var owned = await _tags.ListOwnedAsync(_config.Id, ct);
                var now = _time.GetUtcNow();
                var previous = _boundById;
                var next = new Dictionary<string, BoundTag>(StringComparer.Ordinal);
                var bySeries = new Dictionary<SeriesId, List<BoundTag>>();
                var given = new List<BoundTag>();

                foreach (var entry in owned.Where(entry => entry.Tag.Enabled))
                {
                    var id = entry.Tag.PublicId;
                    var (binding, error) = TelegrafBinding.Parse(entry.Binding);
                    var dataType = entry.Tag.DataType ?? 0;
                    if (binding is null)
                    {
                        var broken = new BoundTag { PublicId = id, DataType = dataType };
                        next[id] = broken;
                        _samples.Writer.TryWrite(new Sample(broken, default, now, error ?? "The tag's binding can't be read."));
                        continue;
                    }

                    BoundTag tag;
                    if (previous.TryGetValue(id, out var known) && known.Series == binding.Series)
                    {
                        tag = known;
                        tag.DataType = dataType;
                        if (restart?.Contains(id) == true) given.Add(tag);
                    }
                    else
                    {
                        tag = new BoundTag { PublicId = id, Series = binding.Series, DataType = dataType };
                        given.Add(tag);
                    }
                    next[id] = tag;
                    if (!bySeries.TryGetValue(binding.Series, out var list)) bySeries[binding.Series] = list = [];
                    list.Add(tag);
                }

                _boundById = next;
                _map = bySeries.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
                _bound = [.. next.Values];

                var stale = State == AgentState.Stale;
                foreach (var tag in given)
                {
                    if (Catalog.TryGet(tag.Series, out var series))
                        _samples.Writer.TryWrite(new Sample(tag, series.Last, series.PointTime, Reseed: true));
                    if (stale) _samples.Writer.TryWrite(new Sample(tag, default, now, StaleDetail(_config)));
                }
                _refreshNeeded = false;
            }
            finally
            {
                _refreshes.Release();
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) _log.LogWarning(ex, "Could not read the tags of Telegraf connection {Name}", _config.Name);
        }
    }

    /// <summary>Once a second: the stale limit, and a refresh that failed earlier.</summary>
    private async Task WatchAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(WatchdogInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                CheckState();
                if (_refreshNeeded) await RefreshBindingsAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>Forwards in groups, because each publish waits for the runtime's durable batch.</summary>
    private async Task PublishSamplesAsync(CancellationToken ct)
    {
        try
        {
            var batch = new List<Sample>(MaxPublishBatch);
            while (await _samples.Reader.WaitToReadAsync(ct))
            {
                batch.Clear();
                while (batch.Count < MaxPublishBatch && _samples.Reader.TryRead(out var sample)) batch.Add(sample);
                // The values of different tags go together; the values of one tag go one after another, so their order holds.
                await Task.WhenAll(batch.GroupBy(sample => sample.Tag).Select(group => PublishGroupAsync(group, ct)));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task PublishGroupAsync(IEnumerable<Sample> samples, CancellationToken ct)
    {
        foreach (var sample in samples) await PublishSampleAsync(sample, ct);
    }

    private async Task PublishSampleAsync(Sample sample, CancellationToken ct)
    {
        var tag = sample.Tag;
        try
        {
            if (sample.BadDetail is { } detail)
            {
                await PublishBadAsync(tag, detail, sample.At, ct);
                Meter.Quality(tag.PublicId, ScadexQualityCode.Bad);
                return;
            }

            if (!sample.Reseed && sample.At.Ticks < tag.LastTicks)
            {
                Interlocked.Increment(ref _outOfOrder);
                return;
            }
            tag.LastTicks = Math.Max(tag.LastTicks, sample.At.Ticks);

            var (value, problem) = TagValues.Fit(sample.Value, tag.DataType);
            if (value is null)
            {
                await PublishBadAsync(tag, problem!, sample.At, ct);
                Meter.Value(tag.PublicId, ScadexQualityCode.Bad);
                return;
            }
            tag.LastValue = value;
            await _tags.PublishAsync(tag.PublicId, value, ScadexQuality.Good, sample.At, cancellationToken: ct);
            Meter.Value(tag.PublicId, ScadexQualityCode.Good);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not store a value for tag {Tag}", tag.PublicId);
        }
    }

    /// <summary>Bad, with the value the tag last held: a lost agent or a wrong type doesn't make the value something else.</summary>
    private async Task PublishBadAsync(BoundTag tag, string detail, DateTimeOffset at, CancellationToken ct)
    {
        var kept = tag.LastValue ?? (await _tags.GetCurrentAsync(tag.PublicId, ct))?.Update.Value ?? ScadexValue.Null();
        await _tags.PublishAsync(tag.PublicId, kept, new ScadexQuality(ScadexQualityCode.Bad, detail), at, cancellationToken: ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        TelegrafConnectionConfig config;
        AgentState from;
        lock (_stateGate)
        {
            from = _state;
            config = _config;
            if (from != AgentState.Stopped)
            {
                _state = AgentState.Stopped;
                StateChangedAt = _time.GetUtcNow();
            }
        }
        if (from != AgentState.Stopped)
            _log.Log(AgentStates.LevelOf(from, AgentState.Stopped), "Telegraf connection {Name}: {From} -> {To}", config.Name, from.Wire(), AgentState.Stopped.Wire());

        _samples.Writer.TryComplete();
        await _stop.CancelAsync();
        foreach (var task in new[] { _publisher, _watchdog })
        {
            if (task is null) continue;
            try { await task; } catch (OperationCanceledException) { }
        }
        _stop.Dispose();
        _refreshes.Dispose();
    }
}

/// <summary>What a field's value becomes in a tag, by the tag's data type.</summary>
internal static class TagValues
{
    /// <summary>
    /// The value to publish for a tag of <paramref name="dataType"/> (the editor's codes; 0 takes whatever comes), or the reason it
    /// doesn't fit. A float tag takes any number; the whole-number types take only whole numbers, and only inside their range.
    /// </summary>
    public static (ScadexValue? Value, string? Problem) Fit(FieldValue field, int dataType)
    {
        switch (dataType)
        {
            case 0:
                return (field.ToValue(), null);
            case 10 or 11 when field.Kind is FieldKind.Float or FieldKind.Integer or FieldKind.Unsigned:
                return (ScadexValue.From(field.AsDouble), null);
            case 8 when field.Kind == FieldKind.Integer:
                return (ScadexValue.From(field.AsLong), null);
            case 8 when field.Kind == FieldKind.Unsigned && field.AsUnsigned <= long.MaxValue:
                return (ScadexValue.From((long)field.AsUnsigned), null);
            case 6 when field.Kind == FieldKind.Integer && field.AsLong is >= int.MinValue and <= int.MaxValue:
                return (ScadexValue.From(field.AsLong), null);
            case 6 when field.Kind == FieldKind.Unsigned && field.AsUnsigned <= int.MaxValue:
                return (ScadexValue.From((long)field.AsUnsigned), null);
            case 9 when field.Kind == FieldKind.Unsigned:
                return (ScadexValue.From(field.AsUnsigned), null);
            case 9 when field.Kind == FieldKind.Integer && field.AsLong >= 0:
                return (ScadexValue.From((ulong)field.AsLong), null);
            case 7 when field.Kind == FieldKind.Unsigned && field.AsUnsigned <= uint.MaxValue:
                return (ScadexValue.From(field.AsUnsigned), null);
            case 7 when field.Kind == FieldKind.Integer && field.AsLong is >= 0 and <= uint.MaxValue:
                return (ScadexValue.From((ulong)field.AsLong), null);
            case 1 when field.Kind == FieldKind.Boolean:
                return (ScadexValue.From(field.AsBool), null);
            case 12 when field.Kind == FieldKind.Text:
                return (ScadexValue.From(field.Text ?? ""), null);
        }

        var name = TypeName(dataType);
        if (name is null) return (null, $"A tag with data type {dataType.ToString(CultureInfo.InvariantCulture)} can't take what an agent sends. Use Double, Int64, UInt64, Boolean or String.");
        var range = field.Kind is FieldKind.Integer or FieldKind.Unsigned && dataType is 6 or 7 or 8 or 9
            ? $" The value {field.Display()} is outside its range."
            : "";
        return (null, $"The agent sent {field.Kind.Article()}, which doesn't fit this tag's data type ({name}).{range}");
    }

    public static string? TypeName(int dataType) => dataType switch
    {
        1 => "Boolean",
        6 => "Int32",
        7 => "UInt32",
        8 => "Int64",
        9 => "UInt64",
        10 => "Float",
        11 => "Double",
        12 => "String",
        _ => null,
    };
}
