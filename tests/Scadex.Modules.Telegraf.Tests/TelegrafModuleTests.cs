using System.Text;
using System.Text.Json;
using Scadex.Modules.Telegraf;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;
using Scadex.Sdk.Tags;
using static Scadex.Modules.Telegraf.Tests.TelegrafTestHelpers;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>The module as the host drives it: connections, the write route's answers, browse, discover and what it reports. No gateway needed.</summary>
public sealed class TelegrafModuleTests
{
    private static readonly byte[] Eight = new byte[8 * 1024 * 1024 + 1];

    private const string Mem = "mem,host=h active=5757820928i,used_percent=38.6,swap=true,label=\"x y\"";

    // ---- the manifest and the form ----

    [Fact]
    public void The_module_says_what_it_is()
    {
        var module = new TelegrafModule();

        Assert.Equal("io.scadex.driver.telegraf", module.Manifest.Id);
        Assert.Equal("Telegraf", module.Manifest.Name);
        Assert.Equal("telegraf", module.Manifest.Technology);
        Assert.Equal(ScadexModuleKind.Driver, module.Manifest.Kind);
        Assert.Contains(DriverCapabilities.SetupSnippet, module.Manifest.Capabilities!);
        Assert.Contains(DriverCapabilities.Browse, module.Manifest.Capabilities!);
        Assert.Equal("agent", module.Driver.ConnectionLabel);
        Assert.Equal("agents", module.Driver.ConnectionLabelPlural);
        Assert.Equal(["staleAfterSeconds"], module.Driver.ConnectionFields.Select(field => field.Key));
        Assert.Equal("60", module.Driver.ConnectionFields[0].DefaultValue);
        Assert.Equal(["measurement", "tags", "field"], module.Driver.BindingFields.Select(field => field.Key));
        Assert.Empty(module.Driver.DiscoverFields);
        Assert.Null(module.Driver.RootBrowseId);
    }

    [Fact]
    public void The_module_declares_a_contract_it_can_be_loaded_against_and_names_its_own_assembly()
    {
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModuleFolder(), "module.json"))).RootElement;

        Assert.Equal("io.scadex.driver.telegraf", manifest.GetProperty("id").GetString());
        Assert.Equal(typeof(TelegrafModule).Assembly.GetName().Name + ".dll", manifest.GetProperty("assembly").GetString());

        // A gateway loads a module whose contract has the same major and the same or an older minor than its own.
        var declared = Version.Parse(manifest.GetProperty("sdkVersion").GetString()!);
        var built = typeof(IScadexDriverModule).Assembly.GetName().Version!;
        Assert.Equal(built.Major, declared.Major);
        Assert.True(declared.Minor <= built.Minor, $"module.json asks for contract {declared}, which is newer than the {built} it is built against.");
        // DriverCapabilities.SetupSnippet, which the manifest lists, came with contract 1.9.
        Assert.True(declared.Minor >= 9, $"module.json says contract {declared}, but the module uses 1.9's setup snippet.");
    }

    [Fact]
    public void The_manifest_id_is_the_one_the_module_json_names()
    {
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(ModuleFolder(), "module.json"))).RootElement;

        Assert.Equal(new TelegrafModule().Manifest.Id, manifest.GetProperty("id").GetString());
        Assert.Equal(TelegrafModule.ModuleId, manifest.GetProperty("id").GetString());
        Assert.Equal(new TelegrafModule().Manifest.Name, manifest.GetProperty("name").GetString());
    }

    /// <summary>The folder with the module's module.json: the test run starts somewhere under it.</summary>
    private static string ModuleFolder()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "module.json")) && File.Exists(Path.Combine(directory.FullName, "Scadex.Modules.Telegraf.csproj")))
                return directory.FullName;
        throw new InvalidOperationException("Could not find the module's folder.");
    }

    // ---- connections ----

    [Fact]
    public async Task A_connection_is_saved_listed_and_shown_with_the_path_an_agent_posts_to()
    {
        await using var host = await TelegrafHarness.StartAsync();

        var created = await host.CreateAsync("Boiler room");

        Assert.True(created.Enabled);
        Assert.Equal(60, created.Configuration.GetProperty("staleAfterSeconds").GetInt32());
        Assert.Equal($"/api/v1/modules/io.scadex.driver.telegraf/ingest/{created.Id}", created.Configuration.GetProperty("url").GetString());
        var listed = Assert.Single(await host.Module.ListConnectionsAsync(default));
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal("Boiler room", (await host.Module.GetConnectionAsync(created.Id, default))!.Name);
        Assert.Null(await host.Module.GetConnectionAsync("nothing", default));
    }

    [Fact]
    public async Task A_connection_with_a_mistake_in_it_is_refused_with_a_sentence()
    {
        await using var host = await TelegrafHarness.StartAsync();
        await host.CreateAsync("Plant");

        Assert.Contains("needs a name", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("  "))).Message);
        Assert.Contains("already exists", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("plant"))).Message);
        Assert.Contains("0 (never) or 1 to 86400", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("A", staleAfterSeconds: -1))).Message);
        Assert.Contains("0 (never) or 1 to 86400", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("B", staleAfterSeconds: 86_401))).Message);
        Assert.Contains("control character", (await Assert.ThrowsAsync<ArgumentException>(() => host.CreateAsync("two\nlines"))).Message);
        var text = JsonSerializer.SerializeToElement(new { staleAfterSeconds = "soon" });
        Assert.Contains("whole number", (await Assert.ThrowsAsync<ArgumentException>(async () =>
            await host.Module.CreateConnectionAsync(new CreateDriverConnection("C", true, text), default))).Message);
        Assert.Single(await host.Module.ListConnectionsAsync(default));
    }

    [Fact]
    public async Task The_stale_limit_may_be_sent_as_text_as_a_form_does_and_an_update_that_leaves_it_out_keeps_it()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var created = await host.Module.CreateConnectionAsync(
            new CreateDriverConnection("Plant", true, JsonSerializer.SerializeToElement(new { staleAfterSeconds = "120" })), default);
        Assert.Equal(120, created.Configuration.GetProperty("staleAfterSeconds").GetInt32());

        var renamed = await host.Module.UpdateConnectionAsync(created.Id, new UpdateDriverConnection("Plant 2", null, null), default);

        Assert.Equal("Plant 2", renamed!.Name);
        Assert.Equal(120, renamed.Configuration.GetProperty("staleAfterSeconds").GetInt32());
        Assert.Null(await host.Module.UpdateConnectionAsync("nothing", new UpdateDriverConnection("x", null, null), default));
    }

    [Fact]
    public async Task Connections_are_applied_when_the_module_starts_and_one_that_cannot_be_read_does_not_stop_the_others()
    {
        var context = new FakeAgentContext(Path.GetTempPath());
        await context.State.PutAsync("connections/good", JsonSerializer.Serialize(new { id = "good", name = "Good", enabled = true, createdAt = DateTimeOffset.UnixEpoch, updatedAt = DateTimeOffset.UnixEpoch, staleAfterSeconds = 60 }));
        await context.State.PutAsync("connections/bad", "{ not json");
        await using var host = await TelegrafHarness.StartAsync(context);

        var answer = await host.PostAsync("good", "m x=1");

        Assert.Equal(204, answer.Status);
    }

    [Fact]
    public async Task A_switched_off_connection_takes_nothing_and_its_tags_read_bad()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Plant");
        var tag = host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);
        Assert.Equal(204, (await host.PostAsync(connection.Id, "m x=1")).Status);
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));

        await host.Module.UpdateConnectionAsync(connection.Id, new UpdateDriverConnection(null, false, null), default);

        Assert.Equal(404, (await host.PostAsync(connection.Id, "m x=1")).Status);
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag, ScadexQualityCode.Bad) == 1));
        Assert.Equal("The connection is disabled.", host.Tags.Latest(tag)!.Quality.Detail);
        Assert.Equal(1.0, host.Tags.Latest(tag)!.Value.Value);
        var states = await host.Module.GetConnectionStatesAsync(default);
        var state = Assert.Single(states);
        Assert.False(state.Enabled);
        Assert.False(state.Connected);
        Assert.Null(state.Details);
    }

    [Fact]
    public async Task A_deleted_connection_takes_nothing_and_a_renamed_one_keeps_its_catalog()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Plant");
        await host.PostAsync(connection.Id, "m x=1");

        await host.Module.UpdateConnectionAsync(connection.Id, new UpdateDriverConnection("Plant renamed", null, null), default);
        Assert.Single((await host.BrowseAsync(connection.Id)).Items);

        await host.Module.DeleteConnectionAsync(connection.Id, default);
        Assert.Equal(404, (await host.PostAsync(connection.Id, "m x=1")).Status);
        Assert.Empty(await host.Module.ListConnectionsAsync(default));
    }

    // ---- the write route ----

    [Fact]
    public async Task A_good_body_is_answered_204_and_an_unknown_connection_404()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        Assert.Equal(204, (await host.PostAsync(connection.Id, Mem)).Status);
        var missing = await host.PostAsync("nothing", Mem);

        Assert.Equal(404, missing.Status);
        Assert.Equal("not found", missing.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_body_with_a_bad_line_is_answered_400_naming_it_and_the_good_lines_are_still_taken()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, "a x=1\nbroken line here\nb y=2i\nc z=oops");

        Assert.Equal(400, answer.Status);
        Assert.Equal("invalid", answer.Body.GetProperty("code").GetString());
        Assert.StartsWith("line 2: ", answer.Body.GetProperty("message").GetString());
        Assert.Equal(2, answer.Body.GetProperty("line").GetInt32());
        Assert.Equal(2, answer.Body.GetProperty("rejected").GetInt32());
        Assert.Equal(2, answer.Body.GetProperty("accepted").GetInt32());
        Assert.Equal(["a", "b"], (await host.BrowseAsync(connection.Id)).Items.Select(item => item.Label));
        var status = await host.Module.GetConnectionStatesAsync(default);
        Assert.Equal(2L, Assert.Single(status).Details!["rejectedLines"].Value);
    }

    [Fact]
    public async Task A_gzip_body_is_read_as_Telegraf_sends_it()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, TelegrafHarness.Gzip(Encoding.UTF8.GetBytes(Mem + " 1700000000000000000\n")), contentEncoding: "gzip");

        Assert.Equal(204, answer.Status);
        Assert.Equal(4, (await host.BrowseAsync(connection.Id, BrowseIds.Join("mem", "host=h"))).Items.Count);
    }

    [Fact]
    public async Task A_body_that_says_it_is_gzip_and_is_not_is_answered_400()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        var answer = await host.PostAsync(connection.Id, Encoding.UTF8.GetBytes(Mem), contentEncoding: "gzip");

        Assert.Equal(400, answer.Status);
        Assert.Contains("Content-Encoding", answer.Body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_body_of_another_encoding_is_refused_and_an_empty_one_is_nothing_to_do()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();

        Assert.Equal(415, (await host.PostAsync(connection.Id, Encoding.UTF8.GetBytes(Mem), contentEncoding: "br")).Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, "")).Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, " \r\n\t \n")).Status);
        Assert.Equal(204, (await host.PostAsync(connection.Id, "# only a comment\n")).Status);
    }

    [Fact]
    public async Task A_body_over_eight_mebibytes_is_answered_413_plain_gzip_or_by_its_declared_length()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var line = Encoding.UTF8.GetBytes("measurement_with_a_long_name,host=h,region=r field_a=1,field_b=2,field_c=3,field_d=4\n");
        var plain = new byte[Eight.Length];
        for (var i = 0; i < plain.Length; i++) plain[i] = line[i % line.Length];

        Assert.Equal(413, (await host.PostAsync(connection.Id, plain)).Status);
        // A few kilobytes that unpack to more than the limit: the limit is on what it becomes.
        var bomb = TelegrafHarness.Gzip(plain);
        Assert.True(bomb.Length < 100_000);
        Assert.Equal(413, (await host.PostAsync(connection.Id, bomb, contentEncoding: "gzip")).Status);
        Assert.Equal(413, (await host.PostAsync(connection.Id, line, contentLength: 9_000_000)).Status);
        // And just under it is taken.
        Assert.Equal(204, (await host.PostAsync(connection.Id, TelegrafHarness.Gzip(plain.AsSpan(0, 8 * 1024 * 1024 / line.Length * line.Length).ToArray()), contentEncoding: "gzip")).Status);
    }

    [Fact]
    public async Task The_precision_of_the_request_is_the_precision_of_the_timestamps()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var tag = host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        Assert.Equal(204, (await host.PostAsync(connection.Id, "m x=1 1700000000", "s")).Status);
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), host.Tags.Of(tag)[0].At);

        var bad = await host.PostAsync(connection.Id, "m x=1", "h");
        Assert.Equal(400, bad.Status);
        Assert.Contains("precision", bad.Body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Telegraf_json_is_read_when_the_body_starts_like_json()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var tag = host.Tags.AddSeries("used", "mem", "host=h", "used", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        var answer = await host.PostAsync(connection.Id, """{"metrics":[{"name":"mem","tags":{"host":"h"},"fields":{"used":1234},"timestamp":1700000000}]}""");

        Assert.Equal(204, answer.Status);
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(1234.0, host.Tags.Of(tag)[0].Value.Value);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), host.Tags.Of(tag)[0].At);

        var bad = await host.PostAsync(connection.Id, """{"name":"mem","fields":{"used":1},"timestamp":1700000000000}""");
        Assert.Equal(400, bad.Status);
        Assert.StartsWith("metric 1: ", bad.Body.GetProperty("message").GetString());
        Assert.Equal(400, (await host.PostAsync(connection.Id, "{ \"name\": ")).Status);
    }

    [Fact]
    public async Task Points_reach_the_tags_bound_to_them_through_the_route()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        var tag = host.Tags.AddSeries("active", "mem", "host=h", "active", connection.Id, dataType: 8);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        await host.PostAsync(connection.Id, Mem + " 1700000000000000000");

        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(5757820928L, host.Tags.Latest(tag)!.Value.Value);
        Assert.Equal(ScadexQualityCode.Good, host.Tags.Latest(tag)!.Quality.Code);
    }

    // ---- browse ----

    [Fact]
    public async Task Browse_lists_measurements_then_tag_sets_then_fields_with_what_the_agent_last_sent()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, $"{Mem} 1700000000000000000\ncpu,host=h,cpu=cpu0 idle=99.5\ncpu,host=h,cpu=cpu1 idle=98.5\nuptime value=7u");

        var root = await host.BrowseAsync(connection.Id);
        Assert.Equal("ok", root.Status);
        Assert.Equal(["cpu", "mem", "uptime"], root.Items.Select(item => item.Label));
        Assert.All(root.Items, item => Assert.True(item.HasChildren));
        Assert.Equal("2", root.Items[0].Metadata!["series"]);

        var cpu = await host.BrowseAsync(connection.Id, root.Items[0].Id);
        Assert.Equal(["cpu=cpu0, host=h", "cpu=cpu1, host=h"], cpu.Items.Select(item => item.Label));

        var mem = await host.BrowseAsync(connection.Id, BrowseIds.Join("mem", "host=h"));
        Assert.Equal(["active   5757820928", "label   x y", "swap   true", "used_percent   38.6"], mem.Items.Select(item => item.Label));
        var active = mem.Items[0];
        Assert.Equal("signal", active.Kind);
        Assert.False(active.HasChildren);
        Assert.Equal(8, active.DataType);
        Assert.Equal("integer", active.Metadata!["type"]);
        Assert.Equal("5757820928", active.Metadata["value"]);
        Assert.True(DateTimeOffset.TryParse(active.Metadata["lastSeen"], out _));
        Assert.Equal("mem", active.Binding.GetProperty("measurement").GetString());
        Assert.Equal("host=h", active.Binding.GetProperty("tags").GetString());
        Assert.Equal("active", active.Binding.GetProperty("field").GetString());
        Assert.Equal(new int?[] { 12, 1, 11 }, mem.Items.Skip(1).Select(item => item.DataType));

        var none = await host.BrowseAsync(connection.Id, BrowseIds.Join("uptime", ""));
        Assert.Equal(9, Assert.Single(none.Items).DataType);
        Assert.Equal("value   7", none.Items[0].Label);
        Assert.Equal("no tags", (await host.BrowseAsync(connection.Id, root.Items[2].Id)).Items[0].Label);
    }

    [Fact]
    public async Task Browse_of_a_connection_that_has_heard_nothing_is_empty_and_of_one_that_is_off_or_unknown_says_so()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var on = await host.CreateAsync("On");
        var off = await host.CreateAsync("Off", enabled: false);

        Assert.Equal(("ok", 0), ((await host.BrowseAsync(on.Id)).Status, (await host.BrowseAsync(on.Id)).Items.Count));
        Assert.Equal("unavailable", (await host.BrowseAsync(off.Id)).Status);
        Assert.Equal("not-found", (await host.BrowseAsync("nothing")).Status);
        Assert.Equal("error", (await host.BrowseAsync(on.Id, "a|b|c|d")).Status);
    }

    // ---- discover ----

    [Fact]
    public async Task Discover_turns_ticked_fields_into_tags_named_for_the_series_with_the_type_the_agent_sent()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, Mem + "\ncpu,cpu=cpu-total,host=h.local usage_idle=99.5");
        var fields = (await host.BrowseAsync(connection.Id, BrowseIds.Join("mem", "host=h"))).Items;

        var proposals = await host.DiscoverAsync(connection.Id, "Plant", [.. fields.Select(item => item.Id)]);

        Assert.Equal(["Plant.mem.h.active", "Plant.mem.h.label", "Plant.mem.h.swap", "Plant.mem.h.used_percent"], proposals.Select(proposal => proposal.SuggestedPath));
        Assert.All(proposals, proposal => Assert.Equal("external", proposal.Kind));
        Assert.Equal(new int?[] { 8, 12, 1, 11 }, proposals.Select(proposal => proposal.DataType));
        Assert.Equal("active", proposals[0].Binding.GetProperty("field").GetString());
        Assert.Equal(fields.Select(item => item.Id), proposals.Select(proposal => proposal.SourceId));

        var dotted = await host.DiscoverAsync(connection.Id, "Plant", BrowseIds.Join("cpu", "cpu=cpu-total,host=h.local", "usage_idle"));
        Assert.Equal("Plant.cpu.cpu-total_h_local.usage_idle", Assert.Single(dotted).SuggestedPath);
        Assert.Equal("cpu=cpu-total,host=h.local", dotted[0].Binding.GetProperty("tags").GetString());
    }

    [Fact]
    public async Task A_proposal_is_a_binding_the_link_follows()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "cpu,host=h,cpu=cpu0 idle=90.5");
        var proposal = Assert.Single(await host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("cpu", "cpu=cpu0,host=h", "idle")));

        var tag = host.Tags.Add("idle", proposal.Binding, connection.Id, dataType: proposal.DataType);
        await host.Module.BindingsChangedAsync([connection.Id], default);

        // The tag is given the value the agent last sent, without waiting for another point.
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 1));
        Assert.Equal(90.5, host.Tags.Latest(tag)!.Value.Value);
        await host.PostAsync(connection.Id, "cpu,cpu=cpu0,host=h idle=91");
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount(tag) == 2));
        Assert.Equal(91.0, host.Tags.Latest(tag)!.Value.Value);
    }

    [Fact]
    public async Task A_measurement_or_a_tag_set_stands_for_all_its_fields_and_a_field_is_proposed_once()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "cpu,host=a idle=1,user=2\ncpu,host=b idle=3\nmem used=4i");

        var all = await host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("cpu"));
        var one = await host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("cpu", "host=a"), BrowseIds.Join("cpu", "host=a", "idle"));

        Assert.Equal(["T.cpu.a.idle", "T.cpu.a.user", "T.cpu.b.idle"], all.Select(proposal => proposal.SuggestedPath));
        Assert.Equal(["T.cpu.a.idle", "T.cpu.a.user"], one.Select(proposal => proposal.SuggestedPath));
    }

    [Fact]
    public async Task Two_series_that_would_be_given_the_same_path_are_told_apart()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "m,k=a.b x=1\nm,k=a_b x=2");

        var proposals = await host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("m"));

        Assert.Equal(["T.m.a_b.x", "T.m.a_b.x_2"], proposals.Select(proposal => proposal.SuggestedPath));
    }

    [Fact]
    public async Task Discover_without_a_target_names_the_tag_from_the_measurement_and_a_series_that_is_gone_is_a_sentence()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync();
        await host.PostAsync(connection.Id, "m x=1");

        Assert.Equal("m.x", Assert.Single(await host.Module.DiscoverAsync(connection.Id, new DriverDiscoverRequest([BrowseIds.Join("m", "", "x")]), default)).SuggestedPath);
        Assert.Contains("isn't among the series", (await Assert.ThrowsAsync<ArgumentException>(() => host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("m", "", "gone")))).Message);
        Assert.Contains("isn't among the measurements", (await Assert.ThrowsAsync<ArgumentException>(() => host.DiscoverAsync(connection.Id, "T", BrowseIds.Join("gone")))).Message);
        Assert.Contains("not a measurement", (await Assert.ThrowsAsync<ArgumentException>(() => host.DiscoverAsync(connection.Id, "T", "a|b|c|d"))).Message);
        Assert.Empty(await host.DiscoverAsync("nothing", "T", BrowseIds.Join("m")));
    }

    // ---- what it reports ----

    [Fact]
    public async Task The_test_says_whether_an_agent_is_sending_and_what_it_is_waiting_for()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Plant", staleAfterSeconds: 30);
        var off = await host.CreateAsync("Off", enabled: false);

        var waiting = await host.Module.TestConnectionAsync(connection.Id, default);
        Assert.False(waiting.Success);
        Assert.Equal("waiting", waiting.Status);
        Assert.Contains("Nothing has arrived", waiting.Message);

        await host.PostAsync(connection.Id, "m x=1\nn y=2");
        host.Time.Advance(TimeSpan.FromSeconds(4));
        var ok = await host.Module.TestConnectionAsync(connection.Id, default);
        Assert.True(ok.Success);
        Assert.Equal("Data arrived 4 s ago. 2 series seen.", ok.Message);

        host.Time.Advance(TimeSpan.FromSeconds(40));
        var stale = await host.Module.TestConnectionAsync(connection.Id, default);
        Assert.False(stale.Success);
        Assert.Equal("stale", stale.Status);
        Assert.Equal("No data from the agent for 30 s", stale.Message);

        Assert.Equal("disabled", (await host.Module.TestConnectionAsync(off.Id, default)).Status);
        Assert.Equal("not-found", (await host.Module.TestConnectionAsync("nothing", default)).Status);
    }

    [Fact]
    public async Task The_gateway_is_told_each_connections_state_and_numbers()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Plant", staleAfterSeconds: 30);
        host.Tags.AddSeries("v", "m", "", "x", connection.Id);
        await host.Module.BindingsChangedAsync([connection.Id], default);
        await host.PostAsync(connection.Id, "m x=1\nbroken");
        Assert.True(await UntilAsync(() => host.Tags.PublishedCount("tag-v") == 1));

        DriverConnectionState state = default!;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            state = Assert.Single(await host.Module.GetConnectionStatesAsync(default));
            if (Equals(state.Details!["good"].Value, 1L)) break;
            await Task.Delay(20);
        }

        Assert.True(state.Connected);
        Assert.Null(state.Error);
        Assert.Equal(1, state.TagCount);
        Assert.Equal($"/api/v1/modules/io.scadex.driver.telegraf/ingest/{connection.Id}", state.Address);
        var details = state.Details!;
        foreach (var key in new[] { "valuesPerSecond", "messagesPerSecond", "good", "uncertain", "bad", "waiting", "series", "points", "rejectedLines", "dropped", "outOfOrder", "lastReceived" })
            Assert.Contains(key, details.Keys);
        Assert.Equal(1L, details["series"].Value);
        Assert.Equal(1L, details["points"].Value);
        Assert.Equal(1L, details["rejectedLines"].Value);
        Assert.Equal(1L, details["good"].Value);
        Assert.Equal(host.Time.GetUtcNow().ToString("O"), details["lastReceived"].Value);
        Assert.DoesNotContain(details.Keys, key => key.Contains('.'));

        host.Time.Advance(TimeSpan.FromSeconds(31));
        var stale = Assert.Single(await host.Module.GetConnectionStatesAsync(default));
        Assert.False(stale.Connected);
        Assert.Equal("No data from the agent for 30 s", stale.Error);
    }

    [Fact]
    public async Task The_setup_text_is_a_telegraf_conf_for_this_connection_with_nothing_secret_in_it()
    {
        await using var host = await TelegrafHarness.StartAsync();
        var connection = await host.CreateAsync("Boiler room");
        var config = new TelegrafConnectionConfig(connection.Id, "Boiler room", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        var text = TelegrafModule.SetupText(config);

        Assert.Contains("[[outputs.influxdb_v2]]", text);
        Assert.Contains($"urls = [\"{{origin}}/api/v1/modules/io.scadex.driver.telegraf/ingest/{connection.Id}\"]", text);
        Assert.Contains("token = \"<an API key with the operator role>\"", text);
        Assert.Contains("organization = ", text);
        Assert.Contains("bucket = ", text);
        Assert.Contains("[[outputs.http]]", text);
        Assert.Contains("data_format = \"influx\"", text);
        Assert.Contains("data_format = \"json\"", text);
        Assert.Contains("json_timestamp_units = \"1s\"", text);
        Assert.Contains("Boiler room", text);
        Assert.DoesNotContain("scx_", text);
        Assert.DoesNotContain("\r", text);
    }

    [Fact]
    public void The_module_maps_its_routes_and_marks_only_the_write_routes_as_ones_an_ingest_key_may_call()
    {
        var routes = new RecordingRoutes();
        new TelegrafModule().MapEndpoints(routes);

        Assert.Equal(5, routes.Routes.Count);
        Assert.True(routes.Find("POST", "/ingest/{connectionId}/api/v2/write")!.WritesTagValues);
        Assert.True(routes.Find("POST", "/ingest/{connectionId}")!.WritesTagValues);
        Assert.True(routes.Has("GET", "/status"));
        Assert.True(routes.Has("GET", "/connections/{id}/setup"));
        Assert.True(routes.Has("GET", "/connections/{id}/series"));
        // Only the write routes may be used by an operator's key: everything else a module maps keeps the role its method gives it.
        Assert.All(routes.Routes.Where(route => route.WritesTagValues), route => Assert.StartsWith("/ingest/", route.Pattern));
        Assert.All(routes.Routes.Where(route => !route.WritesTagValues), route => Assert.Equal("GET", route.Method));
        Assert.DoesNotContain(routes.Routes, route => route.IsPublic);
    }
}
