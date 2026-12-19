using Scadex.Sdk.AspNetCore.Modules;

namespace Scadex.Modules.Telegraf.Tests;

/// <summary>
/// An <see cref="IModuleEndpointRouteBuilder"/> that only remembers what was mapped (and what each route said about itself), so a
/// module's routes can be listed without a gateway. (The gateway's own collector also checks the patterns and applies the policy,
/// and decides which API key may call which route; its tests live in the gateway's repository.)
/// </summary>
internal sealed class RecordingRoutes : IModuleEndpointRouteBuilder
{
    public sealed class Route(string method, string pattern, Delegate handler)
    {
        /// <summary>What the module routes the request to: a test calls it with the values the route would bind.</summary>
        public Delegate Handler { get; } = handler;
        public string Method { get; } = method;
        public string Pattern { get; } = pattern;
        public string? Name { get; set; }
        public string? Summary { get; set; }
        public string? Description { get; set; }
        public bool WritesTagValues { get; set; }
        public bool IsPublic { get; set; }
        public List<int> Statuses { get; } = [];

        public override string ToString() => $"{Method} {Pattern}";
    }

    private readonly List<Route> _routes = [];

    public IReadOnlyList<Route> Routes => _routes;

    public bool Has(string method, string pattern) => Find(method, pattern) is not null;

    public Route? Find(string method, string pattern) => _routes.FirstOrDefault(route => route.Method == method && route.Pattern == pattern);

    public IModuleEndpointConventionBuilder MapGet(string pattern, Delegate handler) => Add("GET", pattern, handler);
    public IModuleEndpointConventionBuilder MapPost(string pattern, Delegate handler) => Add("POST", pattern, handler);
    public IModuleEndpointConventionBuilder MapPut(string pattern, Delegate handler) => Add("PUT", pattern, handler);
    public IModuleEndpointConventionBuilder MapPatch(string pattern, Delegate handler) => Add("PATCH", pattern, handler);
    public IModuleEndpointConventionBuilder MapDelete(string pattern, Delegate handler) => Add("DELETE", pattern, handler);

    private Convention Add(string method, string pattern, Delegate handler)
    {
        var route = new Route(method, pattern, handler);
        _routes.Add(route);
        return new Convention(route);
    }

    private sealed class Convention(Route route) : IModuleEndpointConventionBuilder
    {
        public IModuleEndpointConventionBuilder WithName(string name) { route.Name = name; return this; }
        public IModuleEndpointConventionBuilder WithSummary(string summary) { route.Summary = summary; return this; }
        public IModuleEndpointConventionBuilder WithDescription(string description) { route.Description = description; return this; }
        public IModuleEndpointConventionBuilder Produces(int statusCode, string? contentType = null) { route.Statuses.Add(statusCode); return this; }
        public IModuleEndpointConventionBuilder WritesTagValues() { route.WritesTagValues = true; return this; }
        public IModuleEndpointConventionBuilder Public(PublicRoute limits) { route.IsPublic = true; return this; }
    }
}
