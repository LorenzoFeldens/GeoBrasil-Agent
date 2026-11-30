using System.ComponentModel;
using GeoBrasil.Core.Charts;
using GeoBrasil.Core.Clients;
using Microsoft.Extensions.AI;

namespace GeoBrasil.Core.Tools;

public sealed record ChartResult(bool Displayed, IReadOnlyList<string>? Errors, ChartSpec? Chart);

public sealed record MapResult(bool Displayed, IReadOnlyList<string>? Errors, MapSpec? Map);

/// <summary>
/// Each public Brazilian API becomes one tool. The model decides which to call and chains them:
/// CEP → IBGE municipality code → territorial hierarchy → indicators → neighbors for comparison.
/// </summary>
/// <param name="google">Google Maps tools (geocoding, nearby places, routes, maps); null when no key is configured.</param>
/// <param name="transparencia">Portal da Transparência tools; null when no key is configured.</param>
public sealed class TerritoryTools(
    CepClient cepClient,
    IbgeClient ibge,
    Action<string, string>? onToolCall = null,
    GoogleMapsClient? google = null,
    TransparenciaClient? transparencia = null)
{
    [Description("Resolve a Brazilian postal code (CEP) to its address: street, neighborhood, city, state, coordinates and the 7-digit IBGE municipality code needed by the other tools.")]
    public async Task<object> LookupCep(
        [Description("The CEP, 8 digits, with or without hyphen. Example: 01310-100")] string cep)
    {
        onToolCall?.Invoke(nameof(LookupCep), cep);
        try
        {
            var address = await cepClient.LookupAsync(cep);
            if (address is null)
                return new { error = $"CEP {cep} was not found by ViaCEP or BrasilAPI." };

            // BrasilAPI has no coordinates for many CEPs; Google geocoding fills the gap when configured.
            if (address.Latitude is null && google is not null)
            {
                var query = string.Join(", ", new[] { address.Street, address.Neighborhood, $"{address.City} - {address.State}", address.Cep }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                try
                {
                    if (await google.GeocodeAsync(query) is { } geo)
                        address = address with { Latitude = geo.Latitude, Longitude = geo.Longitude, Source = address.Source + " + Google Geocoding (coordinates)" };
                }
                catch (Exception ex) when (ex is GoogleMapsException or HttpRequestException)
                {
                    // Coordinates are a bonus here; the address itself is still valid.
                }
            }
            return address;
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
    }

    [Description("Get a municipality's territorial hierarchy from IBGE: state, macro-region, meso/microregion and immediate/intermediate geographic regions (including the immediate region id used to find neighboring municipalities).")]
    public async Task<object> GetMunicipalityProfile(
        [Description("7-digit IBGE municipality code, e.g. 3550308 for São Paulo")] string ibgeCode)
    {
        onToolCall?.Invoke(nameof(GetMunicipalityProfile), ibgeCode);
        try
        {
            return await ibge.GetMunicipalityAsync(ibgeCode) as object
                ?? new { error = $"No municipality with IBGE code {ibgeCode}." };
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
    }

    [Description("Get socioeconomic indicators for one or more municipalities from IBGE: population (Census 2022 and latest estimate), area, density, median age, GDP per capita, average formal wage, employment, share of low-income population, fiscal dependency, IDHM, schooling, IDEB, infant mortality and sanitation. Each value comes with its unit, reference year and source. Pass several codes to compare municipalities side by side (max 12).")]
    public async Task<object> GetSocioeconomicIndicators(
        [Description("One or more 7-digit IBGE municipality codes")] string[] ibgeCodes)
    {
        onToolCall?.Invoke(nameof(GetSocioeconomicIndicators), string.Join(", ", ibgeCodes));
        if (ibgeCodes.Length is 0 or > 12)
            return new { error = "Pass between 1 and 12 IBGE codes." };
        try
        {
            return await ibge.GetIndicatorsAsync(ibgeCodes);
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
    }

    [Description("List all municipalities in an IBGE immediate geographic region (região geográfica imediata) — the set of cities that share daily commuting, services and jobs with each other. Use it to find the neighbors of a municipality before comparing them.")]
    public async Task<object> ListImmediateRegionMunicipalities(
        [Description("Immediate region id (6 digits), as returned by GetMunicipalityProfile in ImmediateRegionId")] int immediateRegionId)
    {
        onToolCall?.Invoke(nameof(ListImmediateRegionMunicipalities), immediateRegionId.ToString());
        var list = await ibge.GetImmediateRegionMunicipalitiesAsync(immediateRegionId);
        return list.Count == 0
            ? new { error = $"No municipalities found for immediate region {immediateRegionId}." }
            : list.Select(m => new { m.IbgeCode, m.Name, m.State }).ToList();
    }

    [Description("Search Brazilian municipalities by name (accent-insensitive, partial match) to get their IBGE codes, when the user names a city instead of giving a CEP.")]
    public async Task<object> SearchMunicipality(
        [Description("City name or part of it, e.g. 'Sao Jose' or 'Campinas'")] string name,
        [Description("Optional 2-letter state abbreviation to narrow the search, e.g. 'SP'")] string? state = null)
    {
        onToolCall?.Invoke(nameof(SearchMunicipality), state is null ? name : $"{name}, {state}");
        var results = await ibge.SearchMunicipalitiesAsync(name, state);
        return results.Count == 0
            ? new { error = $"No municipality matching '{name}'." }
            : results.Select(m => new { m.IbgeCode, m.Name, m.State }).ToList();
    }

    public async Task<object> RankMunicipalities(
        [Description("2-letter state abbreviation, e.g. 'RS' for Rio Grande do Sul")] string state,
        [Description("Indicator key (see the tool description for the list)")] string indicator,
        [Description("How many municipalities to return, 1–50. Default 10.")] int top = 10,
        [Description("true for the lowest values first (e.g. smallest cities); false for the highest first")] bool ascending = false)
    {
        onToolCall?.Invoke(nameof(RankMunicipalities), $"{state}, {indicator}, top {top}{(ascending ? ", ascending" : "")}");
        if (IbgeClient.FindIndicator(indicator) is not { } definition)
            return new { error = $"Unknown indicator '{indicator}'. Use one of: {IndicatorKeys}." };
        try
        {
            return await ibge.RankMunicipalitiesAsync(state, definition, Math.Clamp(top, 1, 50), ascending);
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
    }

    public async Task<object> GetIndicatorHistory(
        [Description("One or more 7-digit IBGE municipality codes (max 8)")] string[] ibgeCodes,
        [Description("Indicator key (see the tool description for the list)")] string indicator)
    {
        onToolCall?.Invoke(nameof(GetIndicatorHistory), $"{string.Join(", ", ibgeCodes)}; {indicator}");
        if (IbgeClient.FindIndicator(indicator) is not { } definition)
            return new { error = $"Unknown indicator '{indicator}'. Use one of: {IndicatorKeys}." };
        if (ibgeCodes.Length is 0 or > 8)
            return new { error = "Pass between 1 and 8 IBGE codes." };
        try
        {
            return await ibge.GetIndicatorHistoryAsync(ibgeCodes, definition);
        }
        catch (ArgumentException ex)
        {
            return new { error = ex.Message };
        }
    }

    public object RenderChart(
        [Description("Chart type (see the tool description)")] string type,
        [Description("Chart title, in the user's language, including the reference year when relevant")] string title,
        [Description("Category labels (city names, years, indicator names…), max 40")] string[] labels,
        [Description("1–6 data series; each has one value per label, in label order")] ChartSeries[] series,
        [Description("Unit of the values, e.g. 'pessoas', 'R$', '%'")] string? unit = null,
        [Description("Optional x-axis title")] string? xAxisLabel = null,
        [Description("Optional y-axis title")] string? yAxisLabel = null,
        [Description("Data source and year, e.g. 'IBGE, Censo 2022'")] string? source = null)
    {
        onToolCall?.Invoke(nameof(RenderChart), $"{type}: {title}");
        var spec = new ChartSpec(type?.Trim().ToLowerInvariant() ?? "", title, labels, series, unit, xAxisLabel, yAxisLabel, source);
        var errors = spec.Validate();
        return errors.Count > 0
            ? new ChartResult(Displayed: false, Errors: errors, Chart: null)
            : new ChartResult(Displayed: true, Errors: null, Chart: spec);
    }

    // ----------------------------------------------------------------------------------------------
    // Google Maps
    // ----------------------------------------------------------------------------------------------

    [Description("Geocode any Brazilian address, landmark or place name with Google: returns the formatted address, coordinates, neighborhood, city and state. Use it for places that aren't CEPs, or when lookup_cep has no coordinates.")]
    public Task<object> GeocodeAddress(
        [Description("Address or place, e.g. 'Mercado Público, Porto Alegre' or 'Rua Augusta 1500, São Paulo'")] string address)
    {
        onToolCall?.Invoke(nameof(GeocodeAddress), address);
        return Guard(async () => await google!.GeocodeAsync(address) as object
            ?? new { error = $"Google found no location for '{address}'." });
    }

    public Task<object> FindNearbyPlaces(
        [Description("Latitude of the center, e.g. from lookup_cep")] double latitude,
        [Description("Longitude of the center")] double longitude,
        [Description("Category (see the tool description)")] string category,
        [Description("Search radius in meters, 100–5000. Default 1000 (about a 12-minute walk).")] int radiusMeters = 1000,
        [Description("Maximum places to return, 1–20. Default 10.")] int maxResults = 10)
    {
        onToolCall?.Invoke(nameof(FindNearbyPlaces), $"{category}, {radiusMeters} m");
        return Guard(async () =>
        {
            var radius = Math.Clamp(radiusMeters, 100, 5000);
            var places = await google!.FindNearbyAsync(latitude, longitude, category.Trim().ToLowerInvariant(), radius, maxResults);
            return new
            {
                category, radiusMeters = radius, found = places.Count,
                note = places.Count >= Math.Clamp(maxResults, 1, 20)
                    ? "The result list is capped, so there may be more places in the radius; describe it as 'at least N'."
                    : null,
                places,
                source = "Google Places",
            };
        });
    }

    public Task<object> ComputeRoute(
        [Description("Starting point: a CEP, address or place name")] string origin,
        [Description("Destination: a CEP, address or place name")] string destination,
        [Description("driving, transit, walking or bicycling. Default driving.")] string mode = "driving")
    {
        onToolCall?.Invoke(nameof(ComputeRoute), $"{origin} → {destination} ({mode})");
        return Guard(async () => await google!.ComputeRouteAsync(AsAddress(origin), AsAddress(destination), mode.Trim().ToLowerInvariant()) as object
            ?? new { error = $"Google found no {mode} route from '{origin}' to '{destination}'." });
    }

    public object ShowMap(
        [Description("Map title, e.g. 'Escolas a até 1 km do CEP 01310-100'")] string title,
        [Description("Latitude of the center (shown as a red pin)")] double centerLatitude,
        [Description("Longitude of the center")] double centerLongitude,
        [Description("Up to 15 places to mark, numbered 1–9 then A–F in the order given")] MapMarker[] markers,
        [Description("Zoom: 13 city district, 15 neighborhood (default), 17 streets")] int zoom = 15)
    {
        onToolCall?.Invoke(nameof(ShowMap), title);
        var spec = new MapSpec(title, centerLatitude, centerLongitude, zoom, markers ?? []);
        var errors = spec.Validate();
        return errors.Count > 0 ? new MapResult(false, errors, null) : new MapResult(true, null, spec);
    }

    /// <summary>A bare CEP is ambiguous for Google; anchor it to Brazil.</summary>
    private static string AsAddress(string place)
    {
        var digits = new string(place.Where(char.IsDigit).ToArray());
        return digits.Length == 8 && place.Trim().Length <= 10 ? $"{digits[..5]}-{digits[5..]}, Brasil" : place;
    }

    // ----------------------------------------------------------------------------------------------
    // Portal da Transparência
    // ----------------------------------------------------------------------------------------------

    [Description("Federal social programs paid in a municipality in one month, from the Portal da Transparência: Novo Bolsa Família, BPC (Benefício de Prestação Continuada) and Pé-de-Meia, with total amount (R$) and number of beneficiaries. Without a month it uses the latest month with data (the Portal lags 1–2 months).")]
    public Task<object> GetSocialPrograms(
        [Description("7-digit IBGE municipality code")] string ibgeCode,
        [Description("Optional month, e.g. '2025-09'")] string? month = null)
    {
        onToolCall?.Invoke(nameof(GetSocialPrograms), month is null ? ibgeCode : $"{ibgeCode}, {month}");
        return Guard(async () => await transparencia!.GetSocialProgramsAsync(ibgeCode, month));
    }

    [Description("Federal government transfers to a municipality in one month (constitutional transfers such as FPM, SUS and education funds, and voluntary transfers), grouped by area (saúde, educação…) and transfer type, from the Portal da Transparência.")]
    public Task<object> GetFederalTransfers(
        [Description("7-digit IBGE municipality code")] string ibgeCode,
        [Description("Month, e.g. '2025-09'. Recent months may not be published yet; try 2–3 months back.")] string month)
    {
        onToolCall?.Invoke(nameof(GetFederalTransfers), $"{ibgeCode}, {month}");
        return Guard(async () => await transparencia!.GetTransfersAsync(ibgeCode, month));
    }

    [Description("Federal agreements (convênios, contratos de repasse) with a municipality over the last N years, from the Portal da Transparência: count, total and released value, status breakdown and the 5 largest with their purpose and agency.")]
    public Task<object> GetFederalAgreements(
        [Description("7-digit IBGE municipality code")] string ibgeCode,
        [Description("How many years back to look, 1–10. Default 3.")] int years = 3)
    {
        onToolCall?.Invoke(nameof(GetFederalAgreements), $"{ibgeCode}, {years} anos");
        return Guard(async () => await transparencia!.GetAgreementsAsync(ibgeCode, years));
    }

    /// <summary>Turns the errors a tool can expect into a message for the model instead of a failed run.</summary>
    private static async Task<object> Guard(Func<Task<object>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is GoogleMapsException or TransparenciaException or ArgumentException)
        {
            return new { error = ex.Message };
        }
        catch (HttpRequestException ex)
        {
            return new { error = $"The data source could not be reached: {ex.Message}" };
        }
    }

    public const string RenderChartName = "render_chart";
    public const string ShowMapName = "show_map";

    /// <summary>The Google client, for the web app's map image proxy; null when no key is configured.</summary>
    public GoogleMapsClient? GoogleMaps => google;
    public bool HasTransparencia => transparencia is not null;

    private static string IndicatorKeys => string.Join(", ", IbgeClient.Indicators.Select(i => i.Key));

    private static string IndicatorCatalog => string.Join("; ",
        IbgeClient.Indicators.Select(i => $"{i.Key} = {i.Name}{(i.Unit is null ? "" : $" ({i.Unit})")}"));

    /// <param name="includeCharts">Expose render_chart. Only UIs that can draw charts (the web page) should enable it.</param>
    public IList<AITool> AsAITools(bool includeCharts = false)
    {
        List<AITool> tools =
        [
            AIFunctionFactory.Create(LookupCep, "lookup_cep"),
            AIFunctionFactory.Create(GetMunicipalityProfile, "get_municipality_profile"),
            AIFunctionFactory.Create(GetSocioeconomicIndicators, "get_socioeconomic_indicators"),
            AIFunctionFactory.Create(ListImmediateRegionMunicipalities, "list_immediate_region_municipalities"),
            AIFunctionFactory.Create(SearchMunicipality, "search_municipality"),
            AIFunctionFactory.Create(RankMunicipalities, new AIFunctionFactoryOptions
            {
                Name = "rank_municipalities",
                Description = "Rank all municipalities of a state by one IBGE indicator (latest year per city), e.g. the 10 most " +
                              "populous cities of RS or the lowest IDHM in BA. Returns name, code, value and year for each. " +
                              $"Indicators: {IndicatorCatalog}.",
            }),
            AIFunctionFactory.Create(GetIndicatorHistory, new AIFunctionFactoryOptions
            {
                Name = "get_indicator_history",
                Description = "Get every year IBGE publishes for one indicator and up to 8 municipalities — use it for trends " +
                              "and line charts (e.g. GDP per capita 2010–2023, population estimates by year). " +
                              $"Indicators: {IndicatorCatalog}.",
            }),
        ];

        if (google is not null)
        {
            tools.Add(AIFunctionFactory.Create(GeocodeAddress, "geocode_address"));
            tools.Add(AIFunctionFactory.Create(FindNearbyPlaces, new AIFunctionFactoryOptions
            {
                Name = "find_nearby_places",
                Description = "Find places of one category near a point (usually the CEP's coordinates from lookup_cep), sorted " +
                              "by distance, with name, address, distance in meters and Google rating. Use it for 'what's near this " +
                              "CEP' and infrastructure questions; call it once per category. Categories: " +
                              string.Join(", ", GoogleMapsClient.Categories.Keys) + ".",
            }));
            tools.Add(AIFunctionFactory.Create(ComputeRoute, new AIFunctionFactoryOptions
            {
                Name = "compute_route",
                Description = "Travel distance and time between two places (CEPs, addresses or landmarks) by car (with current " +
                              "traffic), public transit, walking or bicycle, from Google Routes.",
            }));
        }

        if (transparencia is not null)
        {
            tools.Add(AIFunctionFactory.Create(GetSocialPrograms, "get_social_programs"));
            tools.Add(AIFunctionFactory.Create(GetFederalTransfers, "get_federal_transfers"));
            tools.Add(AIFunctionFactory.Create(GetFederalAgreements, "get_federal_agreements"));
        }

        if (includeCharts && google is not null)
        {
            tools.Add(AIFunctionFactory.Create(ShowMap, new AIFunctionFactoryOptions
            {
                Name = ShowMapName,
                Description = "Show a map in the user's chat window: a red pin at the center (e.g. the CEP) and up to 15 numbered " +
                              "markers (e.g. results of find_nearby_places). Use it when the user asks for a map or where things " +
                              "are. After the map, list the markers by number so the user can match them.",
            }));
        }

        if (includeCharts)
        {
            tools.Add(AIFunctionFactory.Create(RenderChart, new AIFunctionFactoryOptions
            {
                Name = RenderChartName,
                Description = "Draw a chart in the user's chat window. Call it only when the user asks for a chart/graph/gráfico " +
                              "(or a visual comparison), after fetching the data with the other tools — never invent values. " +
                              "Types: " + string.Join("; ", ChartSpec.Types.Select(t => $"{t.Key} = {t.Value}")) + ". " +
                              "If it returns errors, fix the spec and call it again. The chart appears where you call it, so " +
                              "write your commentary around it, and don't repeat every value in text.",
            }));
        }

        return tools;
    }
}
