using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;

namespace GeoBrasil.Core;

/// <summary>Builds the agent's tools. Optional integrations switch on when their API key is in the environment.</summary>
public static class ToolFactory
{
    public const string GoogleMapsKeyVariable = "GOOGLE_MAPS_API_KEY";
    public const string TransparenciaKeyVariable = "PORTAL_TRANSPARENCIA_API_KEY";

    public static TerritoryTools FromEnvironment(HttpClient http, Action<string, string>? onToolCall = null)
    {
        var googleKey = Env(GoogleMapsKeyVariable);
        var portalKey = Env(TransparenciaKeyVariable);
        return new TerritoryTools(
            new CepClient(http),
            new IbgeClient(http),
            onToolCall,
            googleKey is null ? null : new GoogleMapsClient(http, googleKey),
            portalKey is null ? null : new TransparenciaClient(http, portalKey));
    }

    /// <summary>Names of the optional integrations that are switched on, for status displays.</summary>
    public static IReadOnlyList<string> EnabledIntegrations(TerritoryTools tools)
    {
        var list = new List<string> { "ViaCEP", "BrasilAPI", "IBGE" };
        if (tools.GoogleMaps is not null) list.Add("Google Maps");
        if (tools.HasTransparencia) list.Add("Portal da Transparência");
        return list;
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : null;
}
