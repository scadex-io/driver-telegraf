using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// The module's routes called the way the gateway calls them: the handler the module mapped, with the values the route would bind, and the
/// result executed into a response. Who may call a route (an API key sent as a Token or a Bearer, and its role) is decided by the gateway
/// before the handler is reached and is tested in the gateway's repository; what is checked here is everything the module itself does with
/// a request, a header or a query.
/// </summary>
public sealed class TelegrafRouteTests
{
    private const string Id = TelegrafModule.ModuleId;
    private const string Write = "/ingest/{connectionId}/api/v2/write";
    private const string Plain = "/ingest/{connectionId}";

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    // ---- what the module says about its routes ----

    [Fact]
    public void Each_route_has_a_name_a_summary_and_the_statuses_it_answers_and_the_names_are_different()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        Assert.All(routes.Routes, route =>
        {
            Assert.False(string.IsNullOrWhiteSpace(route.Name), route.ToString());
            Assert.False(string.IsNullOrWhiteSpace(route.Summary), route.ToString());
            Assert.False(string.IsNullOrWhiteSpace(route.Description), route.ToString());
            Assert.NotEmpty(route.Statuses);
        });
        Assert.Equal(routes.Routes.Count, routes.Routes.Select(route => route.Name).Distinct().Count());
        Assert.Equal(routes.Routes.Count, routes.Routes.Select(route => route.ToString()).Distinct().Count());
    }

    [Fact]
    public void The_write_routes_say_they_answer_204_400_404_and_413_and_the_others_200_and_404()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        foreach (var pattern in new[] { Write, Plain })
            Assert.Equal([204, 400, 404, 413], routes.Find("POST", pattern)!.Statuses.Order());
        Assert.Equal([200], routes.Find("GET", "/status")!.Statuses);
        Assert.Equal([200, 404], routes.Find("GET", "/connections/{id}/setup")!.Statuses.Order());
        Assert.Equal([200, 404], routes.Find("GET", "/connections/{id}/series")!.Statuses.Order());
    }

    [Fact]
    public void The_two_write_routes_are_one_handler_so_the_influx_route_and_the_plain_one_read_a_body_the_same_way()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        Assert.Equal(routes.Find("POST", Write)!.Handler.Method, routes.Find("POST", Plain)!.Handler.Method);
    }

    [Fact]
    public void The_path_the_setup_text_gives_an_agent_is_the_plain_route_under_the_modules_api()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        Assert.True(routes.Has("POST", Plain));
        Assert.Contains($"urls = [\"{{origin}}/api/v1/modules/{Id}/ingest/abc\"]", TelegrafModule.SetupText(TelegrafTestHelpers.AgentConfig(id: "abc")));
    }

    // ---- headers and queries the module must not depend on ----

    [Theory]
    [InlineData("Token scx_secret")]
    [InlineData("Bearer scx_secret")]
    [InlineData("Basic c2VjcmV0")]
    [InlineData("")]
    [InlineData("garbage with spaces")]
    public async Task The_module_takes_what_an_agent_sends_whatever_Authorization_it_carries_because_the_gateway_has_already_decided(string authorization)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes("m x=1"), headers: new Dictionary<string, string> { ["Authorization"] = authorization });

        Assert.Equal(204, answer.Status);
        Assert.Equal(1L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["points"].Value);
    }

    [Fact]
    public async Task What_an_agent_sends_in_Authorization_is_never_stored_or_shown_back()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var headers = new Dictionary<string, string> { ["Authorization"] = "Token scx_the_secret_value", ["X-Api-Key"] = "scx_the_secret_value" };

        var good = await host.PostAsync(connection.Id, Bytes("m x=1"), headers: headers);
        var bad = await host.PostAsync(connection.Id, Bytes("not line protocol"), headers: headers);
        var status = await host.CallAsync("GET", "/status");
        var series = await host.CallAsync("GET", "/connections/{id}/series", connection.Id, null, null, CancellationToken.None);
        var setup = await host.CallAsync("GET", "/connections/{id}/setup", connection.Id, CancellationToken.None);
        var states = await host.Module.GetConnectionStatesAsync(default);

        Assert.Equal(204, good.Status);
        Assert.Equal(400, bad.Status);
        foreach (var text in new[] { bad.Body.ToString(), status.Body.ToString(), series.Body.ToString(), setup.Body.ToString(), JsonSerializer.Serialize(states.Select(state => state.Details!.Keys)) })
            Assert.DoesNotContain("scx_the_secret_value", text);
        Assert.DoesNotContain("scx_", setup.Body.GetProperty("text").GetString());
    }

    [Fact]
    public void The_only_things_the_module_binds_from_a_write_request_are_its_connection_its_precision_and_the_body()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        var parameters = routes.Find("POST", Write)!.Handler.Method.GetParameters().Select(parameter => parameter.Name).ToList();

        // bucket and org, which an influxdb_v2 output adds to the query, and the Authorization header are not read by the module.
        Assert.Equal(["connectionId", "precision", "request", "cancellationToken"], parameters);
    }

    // ---- the connection and the precision ----

    [Fact]
    public async Task An_unknown_connection_is_answered_before_the_precision_or_the_body_is_looked_at()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var untouched = new ThrowingStream();

        var answer = await host.PostAsync("nothing", [], precision: "h", bodyStream: untouched);

        Assert.Equal(404, answer.Status);
        Assert.Equal("not found", answer.Body.GetProperty("code").GetString());
        Assert.Equal("There is no enabled Telegraf connection with this id.", answer.Body.GetProperty("message").GetString());
        Assert.False(untouched.WasRead);
    }

    [Fact]
    public async Task A_precision_that_is_not_one_is_answered_400_before_the_body_is_read()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var untouched = new ThrowingStream();

        var answer = await host.PostAsync(connection.Id, [], precision: "MS", bodyStream: untouched);

        Assert.Equal(400, answer.Status);
        Assert.Equal("invalid", answer.Body.GetProperty("code").GetString());
        Assert.Equal("'MS' is not a precision. Use ns, us, ms or s.", answer.Body.GetProperty("message").GetString());
        Assert.False(untouched.WasRead);
    }

    [Theory]
    [InlineData(null, 1_700_000_000_000_000_000L)]
    [InlineData("", 1_700_000_000_000_000_000L)]
    [InlineData("ns", 1_700_000_000_000_000_000L)]
    [InlineData(" ns ", 1_700_000_000_000_000_000L)]
    [InlineData("us", 1_700_000_000_000_000L)]
    [InlineData("ms", 1_700_000_000_000L)]
    [InlineData(" ms", 1_700_000_000_000L)]
    [InlineData("s", 1_700_000_000L)]
    public async Task Every_precision_the_write_api_has_reads_its_own_timestamps_and_a_padded_one_is_taken(string? precision, long stamp)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var tag = host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        var answer = await host.PostAsync(connection.Id, Bytes($"m x=1 {stamp}"), precision);

        Assert.Equal(204, answer.Status);
        Assert.True(await TelegrafTestHelpers.UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), host.Tags.Of(tag)[0].At);
    }

    [Theory]
    [InlineData("h")]
    [InlineData("NS")]
    [InlineData("n")]
    [InlineData("µs")]
    [InlineData("1s")]
    [InlineData("rfc3339")]
    public async Task A_precision_the_write_api_does_not_have_is_refused_for_line_protocol_and_for_json_alike(string precision)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        Assert.Equal(400, (await host.PostAsync(connection.Id, Bytes("m x=1"), precision)).Status);
        Assert.Equal(400, (await host.PostAsync(connection.Id, Bytes("""{"name":"m","fields":{"x":1}}"""), precision)).Status);
        Assert.Empty((await host.BrowseAsync(connection.Id)).Items);
    }

    [Fact]
    public async Task The_precision_does_not_touch_json_whose_timestamps_are_always_seconds()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var tag = host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        var answer = await host.PostAsync(connection.Id, Bytes("""{"name":"m","fields":{"x":1},"timestamp":1700000000}"""), "ms");

        Assert.Equal(204, answer.Status);
        Assert.True(await TelegrafTestHelpers.UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), host.Tags.Of(tag)[0].At);
    }

    // ---- what kind of body it is ----

    [Theory]
    [InlineData("{\"name\":\"m\",\"fields\":{\"x\":1}}")]
    [InlineData("\n \t {\"name\":\"m\",\"fields\":{\"x\":1}}")]
    [InlineData("[{\"name\":\"m\",\"fields\":{\"x\":1}}]")]
    [InlineData("\r\n[{\"name\":\"m\",\"fields\":{\"x\":1}}]\r\n")]
    [InlineData("m x=1")]
    [InlineData("\n\n  m x=1\n\n")]
    [InlineData("# a comment\nm x=1")]
    public async Task A_body_is_json_when_its_first_byte_that_is_not_a_blank_opens_an_object_or_a_list_and_line_protocol_otherwise(string body)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes(body));

        Assert.Equal(204, answer.Status);
        Assert.Equal(["m"], (await host.BrowseAsync(connection.Id)).Items.Select(item => item.Label));
    }

    [Fact]
    public async Task A_byte_order_mark_in_front_of_json_is_skipped_as_it_is_in_front_of_line_protocol()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, [0xEF, 0xBB, 0xBF, .. Bytes("""{"name":"m","fields":{"x":1}}""")]);

        Assert.Equal(204, answer.Status);
        Assert.Single((await host.BrowseAsync(connection.Id)).Items);
    }

    [Fact]
    public async Task A_byte_order_mark_in_front_of_line_protocol_is_skipped()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, [0xEF, 0xBB, 0xBF, .. Bytes("m x=1\n")]);

        Assert.Equal(204, answer.Status);
        Assert.Single((await host.BrowseAsync(connection.Id)).Items);
    }

    [Fact]
    public async Task A_body_of_a_byte_order_mark_and_blanks_alone_is_nothing_to_do()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        Assert.Equal(204, (await host.PostAsync(connection.Id, [0xEF, 0xBB, 0xBF])).Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, [0xEF, 0xBB, 0xBF, .. Bytes(" \r\n\t")])).Status);
        Assert.Equal(0L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["points"].Value);
    }

    [Fact]
    public async Task A_body_that_is_a_json_value_the_module_cannot_use_is_answered_400_naming_the_metric()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes("[1]"));

        Assert.Equal(400, answer.Status);
        Assert.Equal("metric 1: Expected an object with a name and fields.", answer.Body.GetProperty("message").GetString());
        Assert.Equal(1, answer.Body.GetProperty("line").GetInt32());
        Assert.Equal(0, answer.Body.GetProperty("accepted").GetInt32());
    }

    [Fact]
    public async Task Bytes_that_are_not_text_at_all_are_answered_400_and_do_not_stop_the_module()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var noise = new byte[4096];
        new Random(3).NextBytes(noise);
        noise[0] = (byte)'x';

        var answer = await host.PostAsync(connection.Id, noise);

        Assert.Equal(400, answer.Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, "m x=1")).Status);
    }

    // ---- what a refusal says ----

    [Fact]
    public async Task A_refusal_says_the_first_fault_the_line_it_is_on_and_how_many_there_were_and_how_many_were_taken()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var body = string.Concat(Enumerable.Range(0, 100).Select(i => i % 10 == 3 ? "broken\n" : $"m{i} x=1\n"));

        var answer = await host.PostAsync(connection.Id, body);

        Assert.Equal(400, answer.Status);
        Assert.Equal(4, answer.Body.GetProperty("line").GetInt32());
        Assert.Equal(10, answer.Body.GetProperty("rejected").GetInt32());
        Assert.Equal(90, answer.Body.GetProperty("accepted").GetInt32());
        Assert.StartsWith("line 4: ", answer.Body.GetProperty("message").GetString());
        Assert.Equal(5, answer.Body.EnumerateObject().Count());
        Assert.Equal(10L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["rejectedLines"].Value);
    }

    [Fact]
    public async Task A_garbage_body_is_counted_to_the_last_line_though_only_a_few_faults_are_kept()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, string.Concat(Enumerable.Repeat("garbage\n", 3000)));

        Assert.Equal(400, answer.Status);
        Assert.Equal(3000, answer.Body.GetProperty("rejected").GetInt32());
        Assert.Equal(0, answer.Body.GetProperty("accepted").GetInt32());
        Assert.Equal(3000L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["rejectedLines"].Value);
        Assert.Equal(0L, Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!["points"].Value);
    }

    [Fact]
    public async Task A_body_with_only_faults_does_not_count_as_data_so_a_connection_that_never_got_any_is_still_waiting()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        await host.PostAsync(connection.Id, "garbage");
        var test = await host.Module.TestConnectionAsync(connection.Id, default);

        Assert.False(test.Success);
        Assert.Equal("waiting", test.Status);
        var state = Assert.Single(await host.Module.GetConnectionStatesAsync(default));
        Assert.False(state.Connected);
        Assert.Equal("", state.Details!["lastReceived"].Value);
    }

    // ---- compression ----

    [Theory]
    [InlineData("gzip")]
    [InlineData("GZIP")]
    [InlineData("  gzip  ")]
    [InlineData("Gzip")]
    [InlineData("x-gzip")]
    public async Task A_gzip_body_is_unpacked_whatever_case_the_header_is_in(string header)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, TelegrafHarness.Gzip(Bytes("m x=1\n")), contentEncoding: header);

        Assert.Equal(204, answer.Status);
        Assert.Single((await host.BrowseAsync(connection.Id)).Items);
    }

    [Fact]
    public async Task A_deflate_body_is_unpacked_as_the_zlib_stream_http_means_by_it()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        using var packed = new MemoryStream();
        await using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) await zlib.WriteAsync(Bytes("m x=1\n"));

        var answer = await host.PostAsync(connection.Id, packed.ToArray(), contentEncoding: "deflate");

        Assert.Equal(204, answer.Status);
        Assert.Single((await host.BrowseAsync(connection.Id)).Items);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("IDENTITY")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_body_that_says_it_is_not_packed_is_read_as_it_is(string header)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes("m x=1"), contentEncoding: header);

        Assert.Equal(204, answer.Status);
    }

    [Theory]
    [InlineData("br")]
    [InlineData("zstd")]
    [InlineData("compress")]
    [InlineData("gzip, identity")]
    [InlineData("gzip,gzip")]
    [InlineData("snappy")]
    public async Task Another_encoding_is_answered_415_naming_it_before_the_body_is_read(string header)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var untouched = new ThrowingStream();

        var answer = await host.PostAsync(connection.Id, [], contentEncoding: header, bodyStream: untouched);

        Assert.Equal(415, answer.Status);
        Assert.Equal("unsupported", answer.Body.GetProperty("code").GetString());
        Assert.Contains($"'{header.Trim().ToLowerInvariant()}'", answer.Body.GetProperty("message").GetString());
        Assert.False(untouched.WasRead);
    }

    [Fact]
    public async Task A_body_cut_off_in_the_middle_of_its_gzip_is_never_an_exception_and_the_lines_that_were_whole_are_taken()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var packed = TelegrafHarness.Gzip(Bytes(string.Concat(Enumerable.Range(0, 2000).Select(i => $"m{i:D4} x=1\n"))));

        // The gzip reader of .NET hands back what it unpacked and says nothing of the end that never came: 204, or 400 where it does say.
        var answer = await host.PostAsync(connection.Id, packed[..(packed.Length / 2)], contentEncoding: "gzip");

        Assert.Contains(answer.Status, new[] { 204, 400 });
        var seen = (await host.BrowseAsync(connection.Id)).Items.Select(item => item.Label).ToList();
        Assert.True(seen.Count < 2000);
        Assert.All(seen.SkipLast(1), label => Assert.Matches("^m[0-9]{4}$", label));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    public async Task A_body_that_says_it_is_packed_and_is_text_is_answered_400(string header)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes("m x=1\nn y=2\n"), contentEncoding: header);

        Assert.Equal(400, answer.Status);
        Assert.Equal("invalid", answer.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_gzip_body_with_nothing_in_it_is_either_nothing_to_do_or_a_refusal_and_never_an_exception()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var empty = await host.PostAsync(connection.Id, [], contentEncoding: "gzip");
        var packedNothing = await host.PostAsync(connection.Id, TelegrafHarness.Gzip([]), contentEncoding: "gzip");

        Assert.Contains(empty.Status, new[] { 204, 400 });
        Assert.Equal(204, packedNothing.Status);
    }

    [Fact]
    public async Task Two_gzip_members_one_after_another_are_both_read()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var both = TelegrafHarness.Gzip(Bytes("a x=1\n")).Concat(TelegrafHarness.Gzip(Bytes("b x=1\n"))).ToArray();

        var answer = await host.PostAsync(connection.Id, both, contentEncoding: "gzip");

        Assert.Equal(204, answer.Status);
        Assert.Equal(["a", "b"], (await host.BrowseAsync(connection.Id)).Items.Select(item => item.Label));
    }

    // ---- size ----

    private static byte[] BodyOf(int length)
    {
        var body = new byte[length];
        var first = Bytes("m x=1\n#");
        first.CopyTo(body, 0);
        Array.Fill(body, (byte)'a', first.Length, length - first.Length - 1);
        body[^1] = (byte)'\n';
        return body;
    }

    [Fact]
    public async Task A_body_of_exactly_eight_mebibytes_is_taken_and_one_byte_more_is_refused_in_plain_and_in_gzip()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        const int Limit = 8 * 1024 * 1024;

        Assert.Equal(204, (await host.PostAsync(connection.Id, BodyOf(Limit))).Status);
        Assert.Equal(413, (await host.PostAsync(connection.Id, BodyOf(Limit + 1))).Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, TelegrafHarness.Gzip(BodyOf(Limit)), contentEncoding: "gzip")).Status);
        Assert.Equal(413, (await host.PostAsync(connection.Id, TelegrafHarness.Gzip(BodyOf(Limit + 1)), contentEncoding: "gzip")).Status);
        Assert.Equal(TelegrafModule.MaxBodyBytes, Limit);
    }

    [Theory]
    [InlineData(8 * 1024 * 1024, 204)]
    [InlineData(8 * 1024 * 1024 + 1, 413)]
    [InlineData(long.MaxValue, 413)]
    public async Task The_length_a_request_declares_is_checked_before_a_byte_of_it_is_read(long declared, int expected)
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Bytes("m x=1"), contentLength: declared);

        Assert.Equal(expected, answer.Status);
        if (expected == 413)
        {
            Assert.Equal("request too large", answer.Body.GetProperty("code").GetString());
            Assert.Equal("A request holds at most 8 MiB, as sent and once decompressed. Send it in smaller batches.", answer.Body.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task A_request_that_is_too_large_leaves_the_connection_as_it_was()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        await host.PostAsync(connection.Id, BodyOf(8 * 1024 * 1024 + 1));

        Assert.Empty((await host.BrowseAsync(connection.Id)).Items);
        var state = Assert.Single(await host.Module.GetConnectionStatesAsync(default));
        Assert.Equal(0L, state.Details!["points"].Value);
        Assert.Equal(0L, state.Details["rejectedLines"].Value);
    }

    // ---- cancellation ----

    [Fact]
    public async Task A_request_that_was_cancelled_is_cancelled_and_not_answered_as_a_fault_in_its_body()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.PostAsync(connection.Id, Bytes("m x=1"), cancellationToken: cancelled.Token));

        Assert.Empty((await host.BrowseAsync(connection.Id)).Items);
    }

    [Fact]
    public async Task A_connection_that_drops_in_the_middle_of_the_body_is_an_exception_for_the_host_to_handle_and_the_module_is_unharmed()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        await Assert.ThrowsAsync<IOException>(() => host.PostAsync(connection.Id, [], bodyStream: new ThrowingStream(read: true)));

        Assert.Equal(204, (await host.PostAsync(connection.Id, "m x=1")).Status);
    }

    // ---- many at once ----

    [Fact]
    public async Task Requests_that_arrive_together_are_all_counted_and_none_is_lost()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 64).Select(i =>
            Task.Run(() => host.PostAsync(connection.Id, $"m,host=h{i % 8} x={i},y={i}i\nbroken\n"))));

        Assert.All(answers, answer => Assert.Equal(400, answer.Status));
        var details = Assert.Single(await host.Module.GetConnectionStatesAsync(default)).Details!;
        Assert.Equal(64L, details["points"].Value);
        Assert.Equal(64L, details["rejectedLines"].Value);
        Assert.Equal(16L, details["series"].Value);
    }

    /// <summary>A body that must not be read (or one that fails when it is).</summary>
    private sealed class ThrowingStream(bool read = false) : Stream
    {
        public bool WasRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("the connection was closed");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WasRead = true;
            return read ? throw new IOException("the connection was closed") : ValueTask.FromResult(0);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
