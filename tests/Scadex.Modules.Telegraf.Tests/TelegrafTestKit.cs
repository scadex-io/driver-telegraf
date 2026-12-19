using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Scadex.Modules.Telegraf;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>A tag runtime for a Telegraf link: the tags a connection owns, every value published to them, and a gate to hold publishing back.</summary>
internal sealed class FakeAgentTags : ITagRuntime
{
    private long _next;
    private readonly ConcurrentDictionary<string, ModuleOwnedTag> _owned = new();
    private readonly ConcurrentDictionary<string, TagValueUpdate> _current = new();

    public sealed record Publication(string Tag, ScadexValue Value, ScadexQuality Quality, DateTimeOffset? At);

    public ConcurrentQueue<Publication> Published { get; } = new();

    /// <summary>While set, a publish waits for it: a Core that is behind, so the link's queue fills.</summary>
    public volatile TaskCompletionSource? Gate;

    /// <summary>How many of the next <see cref="ListOwnedAsync"/> calls fail, as a runtime that is away would.</summary>
    public int FailListings;

    /// <summary>Tags whose publish fails, as a store that refuses a value would.</summary>
    public ConcurrentDictionary<string, bool> FailPublishing { get; } = new();

    public int ListCalls => Volatile.Read(ref _listCalls);
    private int _listCalls;

    public string Add(string name, object binding, string instanceId = "agent", int? dataType = null, bool enabled = true)
    {
        var id = $"tag-{name}";
        _owned[id] = new ModuleOwnedTag(
            new TagMetadata((ulong)Interlocked.Increment(ref _next), id, name, "external", enabled, dataType, null, null, null, TelegrafModule.ModuleId, instanceId),
            instanceId,
            JsonSerializer.SerializeToElement(binding));
        return id;
    }

    public string AddSeries(string name, string measurement, string tags, string field, string instanceId = "agent", int? dataType = null, bool enabled = true) =>
        Add(name, new { measurement, tags, field }, instanceId, dataType, enabled);

    public void Remove(string id) => _owned.TryRemove(id, out _);

    public ValueTask<IReadOnlyList<ModuleOwnedTag>> ListOwnedAsync(string? instanceId = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _listCalls);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref FailListings) > 0 && Interlocked.Decrement(ref FailListings) >= 0) throw new IOException("the tag runtime is away");
        return ValueTask.FromResult<IReadOnlyList<ModuleOwnedTag>>(_owned.Values.Where(tag => instanceId is null || tag.InstanceId == instanceId).ToList());
    }

    public async ValueTask<TagValueUpdate> PublishAsync(string tagPublicId, ScadexValue value, ScadexQuality quality, DateTimeOffset? sourceTimestamp = null, string? correlationId = null, CancellationToken cancellationToken = default)
    {
        if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
        if (FailPublishing.ContainsKey(tagPublicId)) throw new IOException("the store refused the value");
        Published.Enqueue(new Publication(tagPublicId, value, quality, sourceTimestamp));
        var update = new TagValueUpdate(1, 1, 1, value, quality, sourceTimestamp ?? DateTimeOffset.UtcNow);
        _current[tagPublicId] = update;
        return update;
    }

    public ValueTask<TagCurrentState?> GetCurrentAsync(string tagPublicId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_owned.TryGetValue(tagPublicId, out var owned) && _current.TryGetValue(tagPublicId, out var update)
            ? new TagCurrentState(owned.Tag, update)
            : null);

    public ValueTask<TagWriteResult> WriteAsync(TagWriteCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public TagValueUpdate? Latest(string tagPublicId) => _current.TryGetValue(tagPublicId, out var update) ? update : null;

    public List<Publication> Of(string tagPublicId) => [.. Published.Where(entry => entry.Tag == tagPublicId)];

    public int PublishedCount(string tagPublicId, ScadexQualityCode? quality = null) =>
        Published.Count(entry => entry.Tag == tagPublicId && (quality is null || entry.Quality.Code == quality));
}

/// <summary>A module state store in memory.</summary>
internal sealed class FakeStateStore : IModuleStateStore
{
    private readonly ConcurrentDictionary<string, string> _entries = new(StringComparer.Ordinal);

    public ValueTask<IReadOnlyList<ModuleStateEntry>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<ModuleStateEntry>>(_entries
            .Where(pair => prefix is null || pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new ModuleStateEntry(pair.Key, pair.Value, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch))
            .ToList());

    public ValueTask<ModuleStateEntry?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_entries.TryGetValue(key, out var json) ? new ModuleStateEntry(key, json, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch) : null);

    public ValueTask PutAsync(string key, string json, CancellationToken cancellationToken = default)
    {
        _entries[key] = json;
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        _entries.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }
}

/// <summary>A logger that keeps the level of each line.</summary>
internal sealed class LevelLogger : ILogger
{
    public List<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
    }

    public List<(LogLevel Level, string Message, Exception? Error)> Snapshot()
    {
        lock (Entries) return [.. Entries];
    }

    /// <summary>The state changes of a link: <c>waiting -> receiving</c> and the like.</summary>
    public List<(LogLevel Level, string Message)> Moves()
    {
        lock (Entries) return [.. Entries.Where(entry => entry.Message.Contains(" -> ", StringComparison.Ordinal)).Select(entry => (entry.Level, entry.Message))];
    }
}

internal sealed class FakeAgentContext(string directory, FakeAgentTags? tags = null) : IModuleContext
{
    public FakeAgentTags FakeTags { get; } = tags ?? new();
    public ITagRuntime Tags => FakeTags;
    public IModuleStateStore State { get; } = new FakeStateStore();
    public ILogger Logger { get; init; } = NullLogger.Instance;
    public string DataDirectory => directory;
}

internal static class TelegrafTestHelpers
{
    /// <summary>Polls until the condition holds or the deadline passes: what a test waits for is an event, not a number of milliseconds.</summary>
    public static async Task<bool> UntilAsync(Func<bool> condition, int milliseconds = 5000)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    public static TelegrafConnectionConfig AgentConfig(int staleAfterSeconds = 60, string name = "Plant agent", string id = "agent", bool enabled = true) =>
        new(id, name, enabled, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, staleAfterSeconds);

    /// <summary>The points of a body of line protocol, which must all be readable.</summary>
    public static List<TelegrafPoint> Points(string lineProtocol, TimePrecision precision = TimePrecision.Nanoseconds)
    {
        var parsed = LineProtocol.Parse(lineProtocol, precision);
        Assert.True(parsed.ErrorCount == 0, parsed.FirstError);
        return parsed.Points;
    }

    /// <summary>One point at <paramref name="at"/> (nanoseconds since 1970 are made from it).</summary>
    public static List<TelegrafPoint> Points(string measurement, string tags, string fields, DateTimeOffset? at = null) =>
        Points($"{measurement}{(tags.Length > 0 ? "," + tags : "")} {fields}{(at is { } time ? " " + ((time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100) : "")}");
}

/// <summary>
/// The module started the way the host starts it, with a clock a test can move, a state store and tags in memory, and a way to post
/// to its write route as a request would arrive. What the route answers is read from the result, so no server is needed.
/// </summary>
internal sealed class TelegrafHarness : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    public TelegrafModule Module { get; }
    public FakeAgentContext Context { get; }
    public FakeTimeProvider Time { get; }
    public FakeAgentTags Tags => Context.FakeTags;

    private TelegrafHarness(TelegrafModule module, FakeAgentContext context, FakeTimeProvider time)
    {
        Module = module;
        Context = context;
        Time = time;
    }

    public static async Task<TelegrafHarness> StartAsync(FakeAgentContext? context = null, FakeTimeProvider? time = null)
    {
        time ??= new FakeTimeProvider(Start);
        context ??= new FakeAgentContext(Path.GetTempPath());
        var module = new TelegrafModule { Time = time };
        await module.StartAsync(context, default);
        return new TelegrafHarness(module, context, time);
    }

    public async Task<DriverConnection> CreateAsync(string name = "Plant agent", int? staleAfterSeconds = null, bool enabled = true)
    {
        var configuration = staleAfterSeconds is { } stale ? JsonSerializer.SerializeToElement(new { staleAfterSeconds = stale }) : JsonSerializer.SerializeToElement(new { });
        return await Module.CreateConnectionAsync(new CreateDriverConnection(name, enabled, configuration), default);
    }

    public sealed record Answer(int Status, JsonElement Body);

    /// <summary>Posts a body to the write route of a connection and reads what it answers.</summary>
    public async Task<Answer> PostAsync(
        string connectionId, byte[] body, string? precision = null, string? contentEncoding = null, long? contentLength = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default, Stream? bodyStream = null)
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Body = bodyStream ?? new MemoryStream(body);
        context.Request.ContentLength = contentLength;
        if (contentEncoding is not null) context.Request.Headers.ContentEncoding = contentEncoding;
        foreach (var (name, value) in headers ?? new Dictionary<string, string>()) context.Request.Headers[name] = value;
        context.Response.Body = new MemoryStream();

        var result = await Module.Ingest(connectionId, precision, context.Request, cancellationToken);
        return await ReadAsync(result, context);
    }

    public Task<Answer> PostAsync(string connectionId, string text, string? precision = null) =>
        PostAsync(connectionId, Encoding.UTF8.GetBytes(text), precision);

    /// <summary>Executes a result the way the gateway would and reads the status and the JSON it wrote.</summary>
    public static async Task<Answer> ReadAsync(IResult result, HttpContext? context = null)
    {
        context ??= new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return new Answer(status, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    /// <summary>
    /// Calls a route's handler the way the gateway routes to it (the module's <c>MapEndpoints</c> gave it the delegate), with the
    /// arguments the route would bind: its path values, its query and a cancellation token.
    /// </summary>
    public async Task<Answer> CallAsync(string method, string pattern, params object?[] arguments)
    {
        var routes = new RecordingRoutes();
        Module.MapEndpoints(routes);
        var handler = routes.Find(method, pattern)?.Handler ?? throw new InvalidOperationException($"The module maps no {method} {pattern}.");
        var returned = handler.DynamicInvoke(arguments);
        if (returned is Task task)
        {
            await task;
            returned = task.GetType().GetProperty("Result")?.GetValue(task);
        }
        if (returned is IResult result) return await ReadAsync(result);
        return new Answer(200, JsonSerializer.SerializeToElement(returned, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    public static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(bytes);
        return output.ToArray();
    }

    public async Task<DriverBrowseResult> BrowseAsync(string connectionId, string? parent = null) =>
        await Module.BrowseAsync(connectionId, new DriverBrowseRequest(parent), default);

    public async Task<IReadOnlyList<DriverTagProposal>> DiscoverAsync(string connectionId, string target, params string[] sourceIds) =>
        await Module.DiscoverAsync(connectionId, new DriverDiscoverRequest(sourceIds, target), default);

    public async ValueTask DisposeAsync() => await Module.StopAsync(default);
}
