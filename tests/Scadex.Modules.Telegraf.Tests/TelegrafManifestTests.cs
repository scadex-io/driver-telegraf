using Scadex.Sdk.AspNetCore.Modules;
using Scadex.Sdk.Drivers;
using Scadex.Sdk.Modules;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>What the module tells the gateway about itself: the interfaces it implements, the things it offers, and the form it asks people to fill in. No gateway needed.</summary>
public sealed class TelegrafManifestTests
{
    private static readonly TelegrafModule Module = new();

    [Fact]
    public void The_module_is_a_driver_that_has_routes_hears_of_its_tags_and_reports_its_connections()
    {
        Assert.IsAssignableFrom<IScadexDriverModule>(Module);
        Assert.IsAssignableFrom<IScadexApiModule>(Module);
        Assert.IsAssignableFrom<IModuleBindingListener>(Module);
        Assert.IsAssignableFrom<IModuleTagRestartHandler>(Module);
        Assert.IsAssignableFrom<IDriverConnectionStates>(Module);
    }

    [Fact]
    public void The_module_offers_what_a_driver_that_is_pushed_to_can_offer_and_nothing_it_cannot_do()
    {
        Assert.Equal(
            ["api", "connections", "test-connection", "browse", "discover", "subscribe", "setup-snippet"],
            Module.Manifest.Capabilities);
        Assert.DoesNotContain(DriverCapabilities.Read, Module.Manifest.Capabilities!);
        Assert.DoesNotContain(DriverCapabilities.Write, Module.Manifest.Capabilities!);
    }

    [Fact]
    public void The_manifest_names_the_module_by_the_id_everything_else_uses()
    {
        Assert.Equal(TelegrafModule.ModuleId, Module.Manifest.Id);
        Assert.Equal("io.scadex.driver.telegraf", TelegrafModule.ModuleId);
        Assert.Equal(ScadexModuleKind.Driver, Module.Manifest.Kind);
        Assert.False(string.IsNullOrWhiteSpace(Module.Manifest.Description));
        Assert.Same(Module.Driver, Module.Manifest.Driver);
    }

    [Fact]
    public void The_form_asks_for_how_long_an_agent_may_be_silent_as_a_number_with_a_default_of_sixty()
    {
        var field = Assert.Single(Module.Driver.ConnectionFields);

        Assert.Equal("staleAfterSeconds", field.Key);
        Assert.Equal(DriverConfigurationFieldType.Number, field.Type);
        Assert.Equal("60", field.DefaultValue);
        Assert.False(field.Required);
        Assert.False(string.IsNullOrWhiteSpace(field.Label));
        Assert.Contains("operator role", field.Help);
        Assert.Equal(60, TelegrafConnectionConfig.From("id", "n", true, default, default, default, null).StaleAfterSeconds);
    }

    [Fact]
    public void A_tag_is_bound_by_a_measurement_and_a_field_that_are_asked_for_and_tags_that_may_be_left_out()
    {
        var fields = Module.Driver.BindingFields.ToDictionary(field => field.Key);

        Assert.Equal(["measurement", "tags", "field"], Module.Driver.BindingFields.Select(field => field.Key));
        Assert.True(fields["measurement"].Required);
        Assert.False(fields["tags"].Required);
        Assert.True(fields["field"].Required);
        Assert.All(fields.Values, field => Assert.Equal(DriverConfigurationFieldType.Text, field.Type));
        Assert.All(fields.Values, field => Assert.False(string.IsNullOrWhiteSpace(field.Help)));
        Assert.Empty(Module.Driver.DiscoverFields);
    }

    [Fact]
    public void The_binding_the_form_asks_for_is_the_binding_the_module_reads()
    {
        // The keys of a binding document are the keys of the form's fields, or a tag made by hand would follow nothing.
        var document = new TelegrafBinding("m", "k=v", "f").ToDocument();

        Assert.Equal(Module.Driver.BindingFields.Select(field => field.Key).Order(), document.Keys.Order());
    }

    [Fact]
    public void The_labels_a_person_sees_name_what_a_connection_is_here_an_agent()
    {
        Assert.Equal("agent", Module.Driver.ConnectionLabel);
        Assert.Equal("agents", Module.Driver.ConnectionLabelPlural);
        Assert.Null(Module.Driver.RootBrowseId);
    }
}
