using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Scadex.Sdk.AspNetCore.Modules;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;

namespace Scadex.Modules.Telegraf;

/// <summary>
/// Receives what Telegraf agents push, as InfluxDB line protocol or Telegraf JSON, and turns the series tags are bound to into tag
/// values. A connection is one agent, or a group of them. Nothing is installed on the agent: its own <c>outputs.influxdb_v2</c> or
/// <c>outputs.http</c> points at the connection's address, with an API key.
/// </summary>
public sealed class TelegrafModule : IScadexDriverModule, IScadexApiModule, IModuleBindingListener, IModuleTagRestartHandler, IDriverConnectionStates
{
    public const string ModuleId = "io.scadex.driver.telegraf";

    /// <summary>What a request may hold, as it arrives and once it is decompressed. Telegraf sends a few hundred kilobytes at most.</summary>
    internal const int MaxBodyBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ConnectionPrefix = "connections/";
    private const string IngestPath = "/api/v1/modules/" + ModuleId + "/ingest/";

    private DateTimeOffset? _startedAt;
    private IModuleStateStore? _state;
    private ITagRuntime? _tags;
    private ILogger? _log;
    private readonly ConcurrentDictionary<string, TelegrafLink> _links = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _linkGate = new(1, 1);

    /// <summary>Tests give the module a clock they can move.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    private static readonly DriverExperienceDescriptor Experience = new(
        "agent",
        "agents",
        [
            new("staleAfterSeconds", "Stale after (seconds)", DriverConfigurationFieldType.Number, DefaultValue: "60",
                Help: "An agent sends when it likes and has no heartbeat, so a silent one can't be told from a quiet one. When nothing has arrived for this long the tags read bad, keeping their last values. 0 never. " +
                      "Point Telegraf's outputs.influxdb_v2 at this connection with an API key that has the operator role: the Set up the agent tab, on the connection, has the whole configuration."),
        ])
    {
        BindingFields =
        [
            new("measurement", "Measurement", DriverConfigurationFieldType.Text, true,
                Help: "The measurement the agent sends, such as the name of an input plugin's output. Browse the connection to see what has arrived."),
            new("tags", "Tags", DriverConfigurationFieldType.Text,
                Help: "Every tag of the series, as name=value pairs separated by commas, in any order. Leave out a tag and the series that has it doesn't match: the match is exact. Empty for a series with no tags."),
            new("field", "Field", DriverConfigurationFieldType.Text, true,
                Help: "The name of one value of the measurement."),
        ],
    };

    public DriverExperienceDescriptor Driver => Experience;

    public ModuleManifest Manifest { get; } = new(
        ModuleId,
        "Telegraf",
        ScadexModuleKind.Driver,
        "Receives what Telegraf agents push, as InfluxDB line protocol or JSON, and turns it into tags.",
        ["api", DriverCapabilities.Connections, DriverCapabilities.TestConnection,
            DriverCapabilities.Browse, DriverCapabilities.Discover, DriverCapabilities.Subscribe, DriverCapabilities.SetupSnippet],
        "telegraf",
        Experience);

    public async ValueTask StartAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        _state = context.State;
        _tags = context.Tags;
        _log = context.Logger;
        _startedAt = Time.GetUtcNow();
        foreach (var entry in await State.ListAsync(ConnectionPrefix, cancellationToken))
        {
            // One unusable stored connection must not fault the whole module.
            try { await ApplyConnectionAsync(Deserialize(entry).Id, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Could not start Telegraf connection {Key}", entry.Key); }
        }
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(_links.Keys.ToList().Select(RemoveLinkAsync)).WaitAsync(cancellationToken);
        _startedAt = null;
        _state = null;
        _tags = null;
    }

    /// <summary>Brings a connection's running link in line with its stored configuration.</summary>
    private async Task ApplyConnectionAsync(string id, CancellationToken ct)
    {
        await _linkGate.WaitAsync(ct);
        try
        {
            var entry = await State.GetAsync(ConnectionPrefix + id, ct);
            var config = entry is null ? null : Deserialize(entry);
            if (config is { Enabled: true })
            {
                // A rename or a new stale limit needs no new link: there is nothing to reconnect.
                if (_links.TryGetValue(id, out var existing))
                {
                    existing.UpdateConfig(config);
                    return;
                }
                var link = new TelegrafLink(config, Tags, _log!, Time);
                _links[id] = link;
                link.Start();
                await link.RefreshBindingsAsync(ct);
                return;
            }

            await RemoveLinkAsync(id);
            MarkConnectionBad(id, config is null ? "The connection was deleted." : "The connection is disabled.");
        }
        finally
        {
            _linkGate.Release();
        }
    }

    private async Task RemoveLinkAsync(string id)
    {
        if (_links.TryRemove(id, out var link)) await link.DisposeAsync();
    }

    /// <summary>With no link running, nothing else would stop these tags reading as Good. Not awaited: it can be slow.</summary>
    private void MarkConnectionBad(string id, string detail)
    {
        var tags = Tags;
        var log = _log!;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var group in (await tags.ListOwnedAsync(id)).Where(tag => tag.Tag.Enabled).Chunk(64))
                {
                    await Task.WhenAll(group.Select(async tag =>
                    {
                        var current = await tags.GetCurrentAsync(tag.Tag.PublicId);
                        if (current?.Update.Quality.Code == ScadexQualityCode.Bad) return;
                        await tags.PublishAsync(tag.Tag.PublicId, current?.Update.Value ?? ScadexValue.Null(), new ScadexQuality(ScadexQualityCode.Bad, detail));
                    }));
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not mark the tags of Telegraf connection {Id} bad", id);
            }
        });
    }

    private async Task SaveAndApplyAsync(TelegrafConnectionConfig config, CancellationToken ct)
    {
        config.Validate();
        await State.PutAsync(ConnectionPrefix + config.Id, JsonSerializer.Serialize(config, JsonOptions), ct);
        await ApplyConnectionAsync(config.Id, ct);
    }

    public async ValueTask BindingsChangedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken cancellationToken)
    {
        foreach (var id in instanceIds)
        {
            if (_links.TryGetValue(id, out var link)) await link.RefreshBindingsAsync(cancellationToken);
        }
    }

    /// <summary>
    /// There is no subscription to make again: a restart gives each of these tags the value the agent last sent for its series,
    /// and takes the tag's data type as it is now.
    /// </summary>
    public async ValueTask RestartTagsAsync(string instanceId, IReadOnlyCollection<string> tagPublicIds, CancellationToken cancellationToken)
    {
        if (_links.TryGetValue(instanceId, out var link)) await link.RefreshBindingsAsync(cancellationToken, restart: tagPublicIds);
    }

    public void MapEndpoints(IModuleEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/status", GetStatus)
            .WithName("status")
            .WithSummary("Get Telegraf module status")
            .WithDescription("Reports each running connection: whether data is arriving, the tags that follow it, and what it has counted.")
            .Produces(200, "application/json");

        // What outputs.influxdb_v2 builds from urls = [".../ingest/{id}"], and what outputs.http posts to as it is.
        endpoints.MapPost("/ingest/{connectionId}/api/v2/write", Ingest)
            .WithName("ingest-influx-write")
            .WithSummary("Receive points the way the InfluxDB write API does")
            .WithDescription("Line protocol or Telegraf JSON, plain or gzip. Query: precision (ns, us, ms or s; line protocol only; default ns). Answers 204, or 400 naming the first line that couldn't be read: the other lines are still taken.")
            .Produces(204)
            .Produces(400, "application/json")
            .Produces(404, "application/json")
            .Produces(413, "application/json")
            .WritesTagValues();

        endpoints.MapPost("/ingest/{connectionId}", Ingest)
            .WithName("ingest")
            .WithSummary("Receive points from an HTTP output")
            .WithDescription("The same as the InfluxDB write route, for outputs.http.")
            .Produces(204)
            .Produces(400, "application/json")
            .Produces(404, "application/json")
            .Produces(413, "application/json")
            .WritesTagValues();

        endpoints.MapGet("/connections/{id}/setup", GetSetup)
            .WithName("setup")
            .WithSummary("Get the Telegraf configuration for a connection")
            .WithDescription("A telegraf.conf to paste. The gateway's address is the placeholder {origin}: only the caller knows how the gateway is reached.")
            .Produces(200, "application/json")
            .Produces(404, "application/json");

        endpoints.MapGet("/connections/{id}/series", GetSeries)
            .WithName("series")
            .WithSummary("List the series an agent has sent")
            .WithDescription("The catalog: measurement, tags, field, type, last value and when it was seen. Query: measurement, limit (default 1000). It holds the last 5000 series seen, and is empty after a restart.")
            .Produces(200, "application/json")
            .Produces(404, "application/json");
    }

    // ---- the write route ----

    internal async Task<IResult> Ingest(string connectionId, string? precision, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!_links.TryGetValue(connectionId, out var link))
            return Problem(404, "not found", "There is no enabled Telegraf connection with this id.");
        if (!TimePrecisions.TryParse(precision, out var timePrecision))
            return Problem(400, "invalid", $"'{precision}' is not a precision. Use ns, us, ms or s.");

        byte[] body;
        try
        {
            var read = await ReadBodyAsync(request, cancellationToken);
            if (read.Refusal is not null) return read.Refusal;
            body = read.Body!;
        }
        catch (InvalidDataException)
        {
            return Problem(400, "invalid", "The body is not valid for its Content-Encoding.");
        }

        if (!IsBlank(body, out var first))
        {
            var parsed = first is (byte)'{' or (byte)'['
                ? TelegrafJson.Parse(body)
                : LineProtocol.Parse(Encoding.UTF8.GetString(body), timePrecision);
            link.Ingest(parsed.Points, parsed.ErrorCount);
            if (parsed.ErrorCount > 0)
            {
                var error = parsed.Errors[0];
                return Results.Json(new
                {
                    code = "invalid",
                    message = parsed.Describe(error),
                    line = error.Line,
                    rejected = parsed.ErrorCount,
                    accepted = parsed.Points.Count,
                }, JsonOptions, statusCode: 400);
            }
        }
        return Results.NoContent();
    }

    /// <summary>The first byte that isn't a space, a line break or a byte order mark; false when the body has nothing else.</summary>
    private static bool IsBlank(byte[] body, out byte first)
    {
        var start = body.AsSpan().StartsWith("﻿"u8) ? 3 : 0;
        for (var i = start; i < body.Length; i++)
        {
            if (body[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            first = body[i];
            return false;
        }
        first = 0;
        return true;
    }

    private static IResult Problem(int status, string code, string message) =>
        Results.Json(new { code, message }, JsonOptions, statusCode: status);

    /// <summary>The body, decompressed. A body that is too large, as sent or as decompressed, is refused with 413.</summary>
    private static async Task<(byte[]? Body, IResult? Refusal)> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        var tooLarge = Problem(StatusCodes.Status413PayloadTooLarge, "request too large", $"A request holds at most {MaxBodyBytes / (1024 * 1024)} MiB, as sent and once decompressed. Send it in smaller batches.");
        if (request.ContentLength > MaxBodyBytes) return (null, tooLarge);

        var encoding = request.Headers.ContentEncoding.ToString().Trim().ToLowerInvariant();
        if (encoding is not ("" or "identity" or "gzip" or "x-gzip" or "deflate"))
            return (null, Problem(StatusCodes.Status415UnsupportedMediaType, "unsupported", $"Content-Encoding '{encoding}' isn't supported. Send the body as it is, or with gzip."));

        var raw = await ReadAtMostAsync(request.Body, MaxBodyBytes, ct);
        if (raw is null) return (null, tooLarge);
        if (encoding is "" or "identity") return (raw, null);

        await using var source = new MemoryStream(raw, writable: false);
        await using Stream decompressed = encoding == "deflate"
            ? new ZLibStream(source, CompressionMode.Decompress)
            : new GZipStream(source, CompressionMode.Decompress);
        var body = await ReadAtMostAsync(decompressed, MaxBodyBytes, ct);
        return body is null ? (null, tooLarge) : (body, null);
    }

    /// <summary>Everything the stream holds, or null when it holds more than <paramref name="limit"/> bytes.</summary>
    private static async Task<byte[]?> ReadAtMostAsync(Stream stream, int limit, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using var collected = new MemoryStream();
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                if (collected.Length + read > limit) return null;
                collected.Write(buffer, 0, read);
            }
            return collected.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---- the other routes ----

    private object GetStatus() => new
    {
        moduleId = Manifest.Id,
        running = _startedAt is not null,
        startedAt = _startedAt,
        connections = _links.Select(pair =>
        {
            var link = pair.Value;
            return new
            {
                id = pair.Key,
                connected = link.Connected,
                state = link.State.Wire(),
                stateChangedAt = link.StateChangedAt,
                tagCount = link.TagCount,
                error = link.LastError,
                seriesCount = link.Catalog.Count,
                pointsReceived = link.PointsReceived,
                rejectedLines = link.RejectedLines,
                droppedSamples = link.DroppedSamples,
                outOfOrder = link.OutOfOrder,
                futureClamped = link.FutureClamped,
                lastReceived = link.LastReceivedAt,
            };
        }).ToList(),
    };

    private async Task<IResult> GetSetup(string id, CancellationToken ct)
    {
        var entry = await State.GetAsync(ConnectionPrefix + id, ct);
        if (entry is null) return Problem(404, "not found", "Connection not found.");
        var config = Deserialize(entry);
        return Results.Json(new
        {
            title = $"telegraf.conf for {config.Name}",
            language = "toml",
            text = SetupText(config),
        }, JsonOptions);
    }

    /// <summary>
    /// The configuration to paste into Telegraf. <c>{origin}</c> stands for how the gateway is reached, which the module can't know
    /// (a proxy, a name, a port): the dashboard fills it in with the address in its own browser bar.
    /// </summary>
    internal static string SetupText(TelegrafConnectionConfig config)
    {
        var address = "{origin}" + IngestPath + config.Id;
        return $$"""
            # Telegraf, sending to the gateway as connection "{{config.Name}}".
            #
            # Make an API key with the operator role (Security > API keys) and put it in token. The gateway reads
            # nothing from organization and bucket, but Telegraf's output wants both to be set.

            [[outputs.influxdb_v2]]
              urls = ["{{address}}"]
              token = "<an API key with the operator role>"
              organization = "scadex"
              bucket = "scadex"

            # The same with the generic HTTP output, as line protocol:
            #
            # [[outputs.http]]
            #   url = "{{address}}"
            #   method = "POST"
            #   data_format = "influx"
            #   content_encoding = "gzip"
            #   [outputs.http.headers]
            #     Authorization = "Bearer <an API key with the operator role>"
            #
            # Or as JSON. The gateway reads timestamps as seconds, which is the default of json_timestamp_units,
            # and every number as a float:
            #
            # [[outputs.http]]
            #   url = "{{address}}"
            #   method = "POST"
            #   data_format = "json"
            #   use_batch_format = true
            #   json_timestamp_units = "1s"
            #   [outputs.http.headers]
            #     Authorization = "Bearer <an API key with the operator role>"
            """;
    }

    private async Task<IResult> GetSeries(string id, string? measurement, int? limit, CancellationToken ct)
    {
        if (await State.GetAsync(ConnectionPrefix + id, ct) is null) return Problem(404, "not found", "Connection not found.");
        _links.TryGetValue(id, out var link);
        var max = Math.Clamp(limit ?? 1000, 1, SeriesCatalog.DefaultCapacity);
        var series = (link?.Catalog.List() ?? [])
            .Where(entry => string.IsNullOrEmpty(measurement) || entry.Id.Measurement == measurement)
            .Take(max)
            .Select(entry => new
            {
                measurement = entry.Id.Measurement,
                tags = entry.Tags.ToDictionary(tag => tag.Key, tag => tag.Value),
                field = entry.Id.Field,
                type = entry.Kind.Wire(),
                value = entry.Last.ToJson(),
                measured = entry.PointTime,
                lastSeen = entry.LastSeen,
                points = entry.Points,
            })
            .ToList();
        return Results.Json(new
        {
            capacity = link?.Catalog.Capacity ?? SeriesCatalog.DefaultCapacity,
            count = link?.Catalog.Count ?? 0,
            evicted = link?.Catalog.Evicted ?? 0,
            series,
        }, JsonOptions);
    }

    // ---- the driver contract ----

    public async ValueTask<IReadOnlyList<DriverConnection>> ListConnectionsAsync(CancellationToken cancellationToken)
    {
        var entries = await State.ListAsync(ConnectionPrefix, cancellationToken);
        return entries.Select(Deserialize).Select(ToDriverConnection).ToList();
    }

    public async ValueTask<DriverConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        return entry is null ? null : ToDriverConnection(Deserialize(entry));
    }

    public async ValueTask<DriverConnection> CreateConnectionAsync(CreateDriverConnection request, CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow();
        var config = TelegrafConnectionConfig.From(Guid.NewGuid().ToString(), request.Name, request.Enabled ?? true, now, now, request.Configuration, current: null);
        await EnsureUniqueNameAsync(config.Name, null, cancellationToken);
        await SaveAndApplyAsync(config, cancellationToken);
        return ToDriverConnection(config);
    }

    public async ValueTask<DriverConnection?> UpdateConnectionAsync(string connectionId, UpdateDriverConnection request, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        if (entry is null) return null;
        var current = Deserialize(entry);
        var updated = TelegrafConnectionConfig.From(
            current.Id, request.Name ?? current.Name, request.Enabled ?? current.Enabled, current.CreatedAt, Time.GetUtcNow(),
            request.Configuration ?? default, current);
        await EnsureUniqueNameAsync(updated.Name, connectionId, cancellationToken);
        await SaveAndApplyAsync(updated, cancellationToken);
        return ToDriverConnection(updated);
    }

    public async ValueTask DeleteConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        await State.DeleteAsync(ConnectionPrefix + connectionId, cancellationToken);
        await ApplyConnectionAsync(connectionId, cancellationToken);
    }

    /// <summary>There is nothing to reach: the test says whether an agent is sending, and if not, what it is waiting for.</summary>
    public async ValueTask<DriverConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken cancellationToken)
    {
        var entry = await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken);
        if (entry is null) return new(false, "not-found", "Connection not found.");
        if (!_links.TryGetValue(connectionId, out var link)) return new(false, "disabled", "The connection is switched off, so it takes nothing.");

        var state = link.CheckState();
        if (state == AgentState.Receiving)
        {
            var ago = Time.GetUtcNow() - (link.LastReceivedAt ?? Time.GetUtcNow());
            return new(true, "ok", $"Data arrived {Seconds(ago)} ago. {link.Catalog.Count.ToString("N0", CultureInfo.InvariantCulture)} series seen.");
        }
        return state == AgentState.Stale
            ? new(false, "stale", link.LastError)
            : new(false, "waiting", "Nothing has arrived from an agent yet. Set up the agent to send to this connection, then test again.");
    }

    private static string Seconds(TimeSpan span) => span.TotalSeconds < 1 ? "less than a second" : $"{(int)span.TotalSeconds} s";

    public async ValueTask<IReadOnlyList<DriverLinkedTag>> ListLinkedTagsAsync(string connectionId, CancellationToken cancellationToken)
    {
        var tags = await Tags.ListOwnedAsync(connectionId, cancellationToken);
        return tags.Select(tag => new DriverLinkedTag(
            tag.Tag.PublicId,
            tag.Tag.Path,
            tag.Tag.DisplayName ?? tag.Tag.Path.Split('.').Last(),
            tag.Tag.Enabled,
            tag.Binding)).ToList();
    }

    /// <summary>
    /// The catalog as folders: a folder for each measurement, in it a folder for each tag set, in that the fields with the last
    /// value the agent sent. Nothing is asked of the agent: this is what it has pushed, so an empty catalog is an agent that hasn't.
    /// </summary>
    public async ValueTask<DriverBrowseResult> BrowseAsync(string connectionId, DriverBrowseRequest request, CancellationToken cancellationToken)
    {
        if (await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken) is null)
            return new("not-found", [], "Connection not found.");
        if (!_links.TryGetValue(connectionId, out var link))
            return new("unavailable", [], "The connection is switched off.");

        var all = link.Catalog.List();
        if (string.IsNullOrEmpty(request.ParentId))
        {
            return new("ok", [.. all.GroupBy(entry => entry.Id.Measurement).Select(group => new DriverBrowseItem(
                BrowseIds.Join(group.Key),
                group.Key,
                "folder",
                true,
                null,
                JsonSerializer.SerializeToElement(new { measurement = group.Key }, JsonOptions),
                new Dictionary<string, string>
                {
                    ["series"] = group.Count().ToString(CultureInfo.InvariantCulture),
                    ["lastSeen"] = group.Max(entry => entry.LastSeen).ToString("O", CultureInfo.InvariantCulture),
                }))]);
        }

        var parts = BrowseIds.Split(request.ParentId);
        switch (parts.Count)
        {
            case 1:
                return new("ok", [.. all.Where(entry => entry.Id.Measurement == parts[0]).GroupBy(entry => entry.Id.Tags).Select(group => new DriverBrowseItem(
                    BrowseIds.Join(parts[0], group.Key),
                    TagSets.Label(group.First().Tags),
                    "folder",
                    true,
                    null,
                    JsonSerializer.SerializeToElement(new { measurement = parts[0], tags = group.Key }, JsonOptions),
                    new Dictionary<string, string>
                    {
                        ["series"] = group.Count().ToString(CultureInfo.InvariantCulture),
                        ["lastSeen"] = group.Max(entry => entry.LastSeen).ToString("O", CultureInfo.InvariantCulture),
                    }))]);
            case 2:
                return new("ok", [.. all.Where(entry => entry.Id.Measurement == parts[0] && entry.Id.Tags == parts[1]).Select(entry => new DriverBrowseItem(
                    BrowseIds.Join(parts[0], parts[1], entry.Id.Field),
                    $"{entry.Id.Field}   {entry.Last.Display()}",
                    "signal",
                    false,
                    entry.Kind.TagDataType(),
                    JsonSerializer.SerializeToElement(TelegrafBinding.Of(entry.Id).ToDocument(), JsonOptions),
                    new Dictionary<string, string>
                    {
                        ["value"] = entry.Last.Display(),
                        ["type"] = entry.Kind.Wire(),
                        ["lastSeen"] = entry.LastSeen.ToString("O", CultureInfo.InvariantCulture),
                    }))]);
            default:
                return new("error", [], $"'{request.ParentId}' is not something this connection can list.");
        }
    }

    /// <summary>
    /// A tag for each ticked field, named <c>target.measurement.tag values.field</c> with the tag values joined by an underscore. A
    /// measurement or a tag set stands for all of its fields. What the agent sent is the data type: a float is Double, an integer
    /// Int64, an unsigned integer UInt64, true or false Boolean and text String.
    /// </summary>
    public async ValueTask<IReadOnlyList<DriverTagProposal>> DiscoverAsync(string connectionId, DriverDiscoverRequest request, CancellationToken cancellationToken)
    {
        if (await State.GetAsync(ConnectionPrefix + connectionId, cancellationToken) is null) return [];
        if (!_links.TryGetValue(connectionId, out var link)) throw new ArgumentException("The connection is switched off.");

        var catalog = link.Catalog;
        var proposals = new List<DriverTagProposal>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<SeriesId>();
        foreach (var sourceId in request.SourceIds)
        {
            var parts = BrowseIds.Split(sourceId);
            if (parts.Count is < 1 or > 3) throw new ArgumentException($"'{sourceId}' is not a measurement, a tag set or a field of this connection.");
            var tagText = "";
            if (parts.Count > 1)
            {
                if (!TagSets.TryParse(parts[1], out var tags, out var problem)) throw new ArgumentException($"'{sourceId}': {problem}");
                tagText = TagSets.Canonical(tags);
            }

            IEnumerable<SeriesEntry> wanted;
            if (parts.Count == 3)
            {
                var id = new SeriesId(parts[0], tagText, parts[2]);
                if (!catalog.TryGet(id, out var entry))
                    throw new ArgumentException($"{parts[2]} of {parts[0]} ({TagSets.Label(TagSetOf(tagText))}) isn't among the series this connection has seen lately. Browse again to see what the agent is sending.");
                wanted = [entry];
            }
            else
            {
                wanted = catalog.List().Where(entry => entry.Id.Measurement == parts[0] && (parts.Count == 1 || entry.Id.Tags == tagText)).ToList();
                if (!wanted.Any()) throw new ArgumentException($"'{parts[0]}' isn't among the measurements this connection has seen lately. Browse again to see what the agent is sending.");
            }

            foreach (var entry in wanted)
            {
                if (!done.Add(entry.Id)) continue;
                var path = JoinPath(request.TargetPath, SuggestedName(entry));
                var unique = path;
                for (var n = 2; !paths.Add(unique); n++) unique = $"{path}_{n}";
                proposals.Add(new DriverTagProposal(
                    BrowseIds.Join(entry.Id.Measurement, entry.Id.Tags, entry.Id.Field),
                    unique,
                    "external",
                    entry.Kind.TagDataType(),
                    JsonSerializer.SerializeToElement(TelegrafBinding.Of(entry.Id).ToDocument(), JsonOptions)));
            }
        }
        return proposals;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> TagSetOf(string tagText) =>
        TagSets.TryParse(tagText, out var tags, out _) ? tags : [];

    /// <summary><c>cpu.cpu0_h.usage_idle</c>: measurement, the tag values, the field. Each part is one path segment.</summary>
    internal static string SuggestedName(SeriesEntry entry)
    {
        var parts = new List<string> { Segment(entry.Id.Measurement) };
        if (entry.Tags.Count > 0) parts.Add(Segment(string.Join('_', entry.Tags.Select(tag => tag.Value))));
        parts.Add(Segment(entry.Id.Field));
        return string.Join('.', parts);
    }

    /// <summary>A name as one segment of a tag path: dots and anything else a path or an expression could trip over become underscores.</summary>
    internal static string Segment(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name) text.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return text.Length == 0 ? "_" : text.ToString();
    }

    private static string JoinPath(string? parent, string leaf) =>
        string.IsNullOrWhiteSpace(parent) ? leaf : $"{parent}.{leaf}";

    private async Task EnsureUniqueNameAsync(string name, string? exceptId, CancellationToken ct)
    {
        var entries = await State.ListAsync(ConnectionPrefix, ct);
        if (entries.Select(Deserialize).Any(x => x.Id != exceptId && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"A Telegraf connection named '{name}' already exists.");
    }

    private static TelegrafConnectionConfig Deserialize(ModuleStateEntry entry) =>
        JsonSerializer.Deserialize<TelegrafConnectionConfig>(entry.Json, JsonOptions)
        ?? throw new InvalidOperationException($"Invalid connection state at '{entry.Key}'.");

    /// <summary>
    /// The connection as the form reads it. <c>url</c> is the path the agent posts to: it is only shown (the list's address column
    /// and the status read it) and is never stored, so a form that sends it back changes nothing.
    /// </summary>
    private static DriverConnection ToDriverConnection(TelegrafConnectionConfig config) => new(
        config.Id,
        config.Name,
        config.Enabled,
        JsonSerializer.SerializeToElement(new { staleAfterSeconds = config.StaleAfterSeconds, url = IngestPath + config.Id }, JsonOptions),
        config.CreatedAt,
        config.UpdatedAt);

    private IModuleStateStore State => _state ?? throw new InvalidOperationException("The Telegraf module has not started.");

    private ITagRuntime Tags => _tags ?? throw new InvalidOperationException("The Telegraf module has not started.");

    /// <summary>Every saved connection, switched off ones too, as the gateway's [system]connection tags show them.</summary>
    public async ValueTask<IReadOnlyList<DriverConnectionState>> GetConnectionStatesAsync(CancellationToken cancellationToken)
    {
        var entries = await State.ListAsync(ConnectionPrefix, cancellationToken);
        return entries.Select(Deserialize).Select(config =>
        {
            _links.TryGetValue(config.Id, out var link);
            Dictionary<string, ScadexValue>? details = null;
            if (link is not null)
            {
                details = link.Meter.Details(link.BoundTagIds, withMessages: true);
                details["series"] = ScadexValue.From((long)link.Catalog.Count);
                details["points"] = ScadexValue.From(link.PointsReceived);
                details["rejectedLines"] = ScadexValue.From(link.RejectedLines);
                details["dropped"] = ScadexValue.From(link.DroppedSamples);
                details["outOfOrder"] = ScadexValue.From(link.OutOfOrder);
                details["lastReceived"] = ScadexValue.From(link.LastReceivedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "");
            }
            return new DriverConnectionState(
                config.Id, config.Name, IngestPath + config.Id, config.Enabled,
                link?.Connected ?? false, link?.TagCount ?? 0, link?.LastError, details);
        }).ToList();
    }
}

/// <summary>What a connection is set up as: a name and how long it may be silent. The same document is stored and shown.</summary>
internal sealed record TelegrafConnectionConfig(
    string Id,
    string Name,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int StaleAfterSeconds = 60)
{
    public const int MaxStaleAfterSeconds = 86_400;

    /// <summary>Throws <see cref="ArgumentException"/> with a sentence for the person who typed it.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new ArgumentException("The connection needs a name.");
        // The name is written into the configuration people paste into Telegraf.
        if (Name.Any(char.IsControl)) throw new ArgumentException("The name can't hold a line break or any other control character.");
        if (StaleAfterSeconds is < 0 or > MaxStaleAfterSeconds)
            throw new ArgumentException("Stale after is 0 (never) or 1 to 86400 seconds.");
    }

    /// <summary>
    /// A configuration made from the form's fields. A number arrives as a number or as text, depending on the client, and a field
    /// that isn't there keeps what the connection had, or the default for a new one.
    /// </summary>
    public static TelegrafConnectionConfig From(
        string id, string name, bool enabled, DateTimeOffset createdAt, DateTimeOffset updatedAt,
        JsonElement configuration, TelegrafConnectionConfig? current) =>
        new(id, name?.Trim() ?? "", enabled, createdAt, updatedAt, Number(configuration, "staleAfterSeconds") ?? current?.StaleAfterSeconds ?? 60);

    private static int? Number(JsonElement configuration, string key)
    {
        if (configuration is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty(key, out var property)) return null;
        switch (property.ValueKind)
        {
            case JsonValueKind.Number when property.TryGetInt32(out var number): return number;
            case JsonValueKind.String when string.IsNullOrWhiteSpace(property.GetString()): return null;
            case JsonValueKind.String when int.TryParse(property.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed): return parsed;
            case JsonValueKind.Null: return null;
            default: throw new ArgumentException($"'{key}' has to be a whole number.");
        }
    }
}

/// <summary>Browse ids: the parts of a series joined by a bar, with a backslash or a bar inside a part escaped.</summary>
internal static class BrowseIds
{
    public static string Join(params string[] parts) =>
        string.Join('|', parts.Select(part => part.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal)));

    public static List<string> Split(string id)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        for (var i = 0; i < id.Length; i++)
        {
            var c = id[i];
            if (c == '\\' && i + 1 < id.Length && id[i + 1] is '\\' or '|')
            {
                part.Append(id[++i]);
            }
            else if (c == '|')
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else
            {
                part.Append(c);
            }
        }
        parts.Add(part.ToString());
        return parts;
    }
}
