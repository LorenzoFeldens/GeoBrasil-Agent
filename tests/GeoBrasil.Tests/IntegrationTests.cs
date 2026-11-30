using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GeoBrasil.Core;
using GeoBrasil.Core.Charts;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;
using GeoBrasil.Web;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeoBrasil.Tests;

public class GoogleMapsClientTests
{
    private const string Key = "test-google-key";

    [Fact]
    public async Task Geocode_parses_location_and_address_components()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://maps.googleapis.com/maps/api/geocode/json"] = (HttpStatusCode.OK, """
                {"status":"OK","results":[{"formatted_address":"Av. Paulista, 1000 - Bela Vista, São Paulo - SP, 01310-100, Brasil",
                  "geometry":{"location":{"lat":-23.5651,"lng":-46.6519},"location_type":"ROOFTOP"},
                  "address_components":[
                    {"long_name":"Bela Vista","short_name":"Bela Vista","types":["sublocality_level_1","sublocality","political"]},
                    {"long_name":"São Paulo","short_name":"São Paulo","types":["administrative_area_level_2","political"]},
                    {"long_name":"São Paulo","short_name":"SP","types":["administrative_area_level_1","political"]},
                    {"long_name":"01310-100","short_name":"01310-100","types":["postal_code"]}]}]}
                """),
        }, out var handler);

        var result = await new GoogleMapsClient(http, Key).GeocodeAsync("Av. Paulista 1000, São Paulo");

        Assert.NotNull(result);
        Assert.Equal((-23.5651, -46.6519), (result.Latitude, result.Longitude));
        Assert.Equal(("Bela Vista", "São Paulo", "SP", "01310-100"), (result.Neighborhood, result.City, result.State, result.PostalCode));
        Assert.Contains("key=test-google-key", handler.Requests[0]);
        Assert.Contains("region=br", handler.Requests[0]);
    }

    [Fact]
    public async Task Geocode_surfaces_googles_error_message()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://maps.googleapis.com/"] = (HttpStatusCode.OK,
                """{"status":"REQUEST_DENIED","error_message":"This API project is not authorized to use this API.","results":[]}"""),
        }, out _);

        var ex = await Assert.ThrowsAsync<GoogleMapsException>(() => new GoogleMapsClient(http, Key).GeocodeAsync("x"));
        Assert.Contains("REQUEST_DENIED", ex.Message);
        Assert.Contains("not authorized", ex.Message);
    }

    [Fact]
    public async Task Nearby_search_sends_types_key_and_field_mask_and_sorts_by_distance()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://places.googleapis.com/v1/places:searchNearby"] = (HttpStatusCode.OK, """
                {"places":[
                  {"displayName":{"text":"Drogasil Longe"},"formattedAddress":"Rua A","location":{"latitude":-23.5700,"longitude":-46.6519},"rating":4.1,"userRatingCount":200},
                  {"displayName":{"text":"Droga Raia Perto"},"location":{"latitude":-23.5652,"longitude":-46.6519},"primaryTypeDisplayName":{"text":"Farmácia"}}]}
                """),
        }, out var handler);

        var places = await new GoogleMapsClient(http, Key).FindNearbyAsync(-23.5651, -46.6519, "pharmacies", 1000, 10);

        Assert.Equal(["Droga Raia Perto", "Drogasil Longe"], places.Select(p => p.Name));
        Assert.InRange(places[0].DistanceMeters, 5, 20);
        Assert.InRange(places[1].DistanceMeters, 520, 570);
        Assert.Equal("Farmácia", places[0].Type);

        var request = handler.Captured.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal(Key, request.Headers["X-Goog-Api-Key"]);
        Assert.Contains("places.displayName", request.Headers["X-Goog-FieldMask"]);
        var body = JsonDocument.Parse(request.Body!).RootElement;
        Assert.Equal(["pharmacy", "drugstore"], body.GetProperty("includedTypes").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(1000, body.GetProperty("locationRestriction").GetProperty("circle").GetProperty("radius").GetDouble());
    }

    [Fact]
    public async Task Places_errors_become_readable_exceptions()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://places.googleapis.com/"] = (HttpStatusCode.Forbidden,
                """{"error":{"code":403,"message":"Places API (New) has not been used in project 123 before or it is disabled.","status":"PERMISSION_DENIED"}}"""),
        }, out _);

        var ex = await Assert.ThrowsAsync<GoogleMapsException>(() =>
            new GoogleMapsClient(http, Key).FindNearbyAsync(-23.5, -46.6, "schools", 1000, 5));
        Assert.Contains("403", ex.Message);
        Assert.Contains("has not been used", ex.Message);
    }

    [Theory]
    [InlineData("driving", "DRIVE", true)]
    [InlineData("transit", "TRANSIT", false)]
    public async Task Route_parses_duration_and_only_drive_uses_traffic(string mode, string travelMode, bool traffic)
    {
        var http = FakeHttp.Client(new()
        {
            ["https://routes.googleapis.com/directions/v2:computeRoutes"] = (HttpStatusCode.OK, """
                {"routes":[{"distanceMeters":9150,"duration":"1563s","localizedValues":{"distance":{"text":"9,2 km"},"duration":{"text":"26 min"}}}]}
                """),
        }, out var handler);

        var route = await new GoogleMapsClient(http, Key).ComputeRouteAsync("01310-100, Brasil", "Aeroporto de Congonhas", mode);

        Assert.NotNull(route);
        Assert.Equal((9150, 1563, "9,2 km", "26 min"), (route.DistanceMeters, route.DurationSeconds, route.DistanceText, route.DurationText));
        var body = JsonDocument.Parse(handler.Captured.Single().Body!).RootElement;
        Assert.Equal(travelMode, body.GetProperty("travelMode").GetString());
        Assert.Equal(traffic, body.TryGetProperty("routingPreference", out _));
    }
}

public class TransparenciaClientTests
{
    private const string Base = "https://api.portaldatransparencia.gov.br/api-de-dados/";
    private static readonly Func<DateOnly> Nov15 = () => new DateOnly(2025, 11, 15);

    private static string Benefit(string tipo, decimal valor, int qtd) => $$"""
        [{"id":1,"dataReferencia":"2025-09-01","municipio":{"codigoIBGE":"2927408","nomeIBGE":"SALVADOR"},
          "tipo":{"id":1,"descricao":"{{tipo}}"},"valor":{{valor.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"quantidadeBeneficiados":{{qtd}}}]
        """;

    [Fact]
    public async Task Social_programs_walk_back_to_the_latest_month_with_data_and_send_the_key()
    {
        var http = FakeHttp.Client(new()
        {
            [$"{Base}novo-bolsa-familia-por-municipio?mesAno=202510"] = (HttpStatusCode.OK, "[]"),
            [$"{Base}bpc-por-municipio?mesAno=202510"] = (HttpStatusCode.OK, "[]"),
            [$"{Base}pe-de-meia-por-municipio?mesAno=202510"] = (HttpStatusCode.OK, "[]"),
            [$"{Base}novo-bolsa-familia-por-municipio?mesAno=202509"] = (HttpStatusCode.OK, Benefit("Novo Bolsa Família", 180000000.5m, 270000)),
            [$"{Base}bpc-por-municipio?mesAno=202509"] = (HttpStatusCode.OK, Benefit("BPC", 95000000m, 60000)),
            [$"{Base}pe-de-meia-por-municipio?mesAno=202509"] = (HttpStatusCode.OK, "[]"),
        }, out var handler);

        var result = await new TransparenciaClient(http, "portal-key", Nov15).GetSocialProgramsAsync("2927408", null);

        Assert.Equal("09/2025", result.Month);
        Assert.Equal("SALVADOR", result.Municipality);
        Assert.Equal(["Novo Bolsa Família", "BPC"], result.Programs.Select(p => p.Program));
        Assert.Equal(270000, result.Programs[0].Beneficiaries);
        Assert.All(handler.Captured, r => Assert.Equal("portal-key", r.Headers["chave-api-dados"]));
        Assert.Contains(handler.Requests, u => u.Contains("codigoIbge=2927408"));
    }

    [Fact]
    public async Task Transfers_parse_brazilian_money_strings_and_group_by_area()
    {
        var page1 = """
            [{"tipoTransferencia":"Constitucionais e Royalties","funcao":{"descricao":"Encargos especiais"},"valor":"12.345.678,90"},
             {"tipoTransferencia":"Legais, Voluntárias e Específicas","funcao":{"descricao":"Saúde"},"valor":"1.000.000,00"},
             {"tipoTransferencia":"Legais, Voluntárias e Específicas","funcao":{"descricao":"Saúde"},"valor":"500.000,10"}]
            """;
        var http = FakeHttp.Client(new()
        {
            [$"{Base}despesas/transferencias?mesAno=202509&codigoIbge=4314407&pagina=1"] = (HttpStatusCode.OK, page1),
            [$"{Base}despesas/transferencias?mesAno=202509&codigoIbge=4314407&pagina=2"] = (HttpStatusCode.OK, "[]"),
        }, out _);

        var result = await new TransparenciaClient(http, "k", Nov15).GetTransfersAsync("4314407", "2025-09");

        Assert.Equal(13845679.00m, result.Total);
        Assert.Equal(3, result.Records);
        Assert.False(result.Truncated);
        Assert.Equal(("Encargos especiais", 12345678.90m), (result.ByArea[0].Category, result.ByArea[0].Amount));
        Assert.Equal(("Saúde", 1500000.10m, 2), (result.ByArea[1].Category, result.ByArea[1].Amount, result.ByArea[1].Records));
    }

    [Fact]
    public async Task Agreements_use_the_date_window_and_rank_the_largest()
    {
        var items = string.Join(",", Enumerable.Range(1, 7).Select(i =>
            $$"""{"dimConvenio":{"objeto":"Obra {{i}}"},"orgao":{"nome":"Ministério {{i}}"},"situacao":"{{(i % 2 == 0 ? "EM EXECUÇÃO" : "CONCLUÍDO")}}","valor":{{i * 100000}},"valorLiberado":{{i * 50000}}}"""));
        var http = FakeHttp.Client(new()
        {
            [$"{Base}convenios?codigoIBGE=4314407&dataInicial=15/11/2022&dataFinal=15/11/2025&pagina=1"] = (HttpStatusCode.OK, $"[{items}]"),
            [$"{Base}convenios?codigoIBGE=4314407&dataInicial=15/11/2022&dataFinal=15/11/2025&pagina=2"] = (HttpStatusCode.OK, "[]"),
        }, out _);

        var result = await new TransparenciaClient(http, "k", Nov15).GetAgreementsAsync("4314407", 3);

        Assert.Equal(7, result.Count);
        Assert.Equal(2_800_000m, result.TotalValue);
        Assert.Equal(1_400_000m, result.TotalReleased);
        Assert.Equal(["Obra 7", "Obra 6", "Obra 5", "Obra 4", "Obra 3"], result.Largest.Select(a => a.Object));
        Assert.Equal(["CONCLUÍDO", "EM EXECUÇÃO"], result.ByStatus.Select(s => s.Category));
    }

    [Fact]
    public async Task Rejected_key_becomes_a_readable_error()
    {
        var http = FakeHttp.Client(new() { [Base] = (HttpStatusCode.Unauthorized, "{}") }, out _);
        var ex = await Assert.ThrowsAsync<TransparenciaException>(() =>
            new TransparenciaClient(http, "bad", Nov15).GetTransfersAsync("4314407", "2025-09"));
        Assert.Contains("PORTAL_TRANSPARENCIA_API_KEY", ex.Message);
    }

    [Theory]
    [InlineData("2025-09", "202509")]
    [InlineData("09/2025", "202509")]
    [InlineData("202509", "202509")]
    public void Month_formats_are_normalized(string input, string expected) =>
        Assert.Equal(expected, TransparenciaClient.NormalizeMonth(input));

    [Theory]
    [InlineData("2025-13")]
    [InlineData("setembro")]
    public void Invalid_months_are_rejected(string input) =>
        Assert.Throws<ArgumentException>(() => TransparenciaClient.NormalizeMonth(input));
}

public class IntegrationToolTests
{
    private static TerritoryTools Tools(HttpClient http, bool google, bool portal) => new(
        new CepClient(http), new IbgeClient(http), null,
        google ? new GoogleMapsClient(http, "g") : null,
        portal ? new TransparenciaClient(http, "p") : null);

    [Fact]
    public void Optional_tools_appear_only_when_their_key_is_configured()
    {
        var http = new HttpClient();
        var none = Tools(http, false, false).AsAITools(includeCharts: true).Select(t => t.Name).ToList();
        var all = Tools(http, true, true).AsAITools(includeCharts: true).Select(t => t.Name).ToList();
        var consoleAll = Tools(http, true, true).AsAITools(includeCharts: false).Select(t => t.Name).ToList();

        string[] google = ["geocode_address", "find_nearby_places", "compute_route"];
        string[] portal = ["get_social_programs", "get_federal_transfers", "get_federal_agreements"];
        Assert.DoesNotContain(none, n => google.Contains(n) || portal.Contains(n) || n == "show_map");
        Assert.All(google.Concat(portal).Append("show_map"), n => Assert.Contains(n, all));
        Assert.DoesNotContain("show_map", consoleAll); // maps need a UI that can draw them
    }

    [Fact]
    public async Task Lookup_cep_fills_missing_coordinates_with_google_geocoding()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, """{"logradouro":"Rua X","bairro":"Centro","localidade":"Pelotas","uf":"RS","ibge":"4314407"}"""),
            ["https://brasilapi.com.br/"] = (HttpStatusCode.NotFound, "{}"),
            ["https://maps.googleapis.com/maps/api/geocode/"] = (HttpStatusCode.OK, """
                {"status":"OK","results":[{"formatted_address":"Rua X, Pelotas","geometry":{"location":{"lat":-31.77,"lng":-52.34},"location_type":"GEOMETRIC_CENTER"},"address_components":[]}]}
                """),
        }, out var handler);

        var address = Assert.IsType<CepAddress>(await Tools(http, true, false).LookupCep("96010-000"));

        Assert.Equal((-31.77, -52.34), (address.Latitude!.Value, address.Longitude!.Value));
        Assert.Contains("Google Geocoding", address.Source);
        Assert.Contains(handler.Requests, u => u.Contains("Pelotas"));
    }

    [Fact]
    public async Task Tool_errors_go_back_to_the_model_instead_of_failing_the_run()
    {
        var http = FakeHttp.Client(new() { ["https://routes.googleapis.com/"] = (HttpStatusCode.OK, """{"routes":[]}""") }, out var handler);
        var tools = Tools(http, true, true);

        var badCategory = JsonSerializer.Serialize(await tools.FindNearbyPlaces(-23.5, -46.6, "dragons"));
        var noRoute = JsonSerializer.Serialize(await tools.ComputeRoute("01310100", "Lua"));
        var badMonth = JsonSerializer.Serialize(await tools.GetFederalTransfers("4314407", "ontem"));

        Assert.Contains("Unknown category", badCategory);
        Assert.Contains("no driving route", noRoute);
        Assert.Contains("Month must look like", badMonth);
        // A bare CEP is anchored to Brazil before it goes to Google.
        Assert.Contains("01310-100, Brasil", handler.Captured.Single().Body);
    }

    [Fact]
    public void Map_specs_are_validated()
    {
        Assert.Empty(new MapSpec("Ok", -23.5, -46.6, 15, [new MapMarker(-23.51, -46.61, "A")]).Validate());
        Assert.Contains(new MapSpec("", -23.5, -46.6, 15, []).Validate(), e => e.Contains("Title"));
        Assert.Contains(new MapSpec("x", 123, -46.6, 15, []).Validate(), e => e.Contains("Center"));
        Assert.Contains(new MapSpec("x", -23.5, -46.6, 25, []).Validate(), e => e.Contains("Zoom"));
        var tooMany = Enumerable.Range(0, 16).Select(i => new MapMarker(-23.5, -46.6, $"P{i}")).ToArray();
        Assert.Contains(new MapSpec("x", -23.5, -46.6, 15, tooMany).Validate(), e => e.Contains("at most 15"));
        Assert.Equal(["1", "9", "A", "F"], new[] { 0, 8, 9, 14 }.Select(MapSpec.MarkerLabel));
    }

    [Fact]
    public async Task Web_stream_sends_map_events()
    {
        var tools = Tools(new HttpClient(), true, false);
        var agent = ModelFactory.BuildAgent(new ModelSetup(new MapModel(), "Test", "scripted", new ChatOptions()), tools, includeCharts: true);
        var conversation = new Conversation("m1", await agent.CreateSessionAsync());
        var events = new List<(string Name, object Data)>();

        await new ChatStreamer(agent, NullLogger<ChatStreamer>.Instance)
            .StreamAsync(conversation, "mapa", (n, d) => { events.Add((n, d)); return Task.CompletedTask; }, default);

        var map = Assert.IsType<MapSpec>(events.First(e => e.Name == "map").Data);
        Assert.Equal("Farmácias perto do CEP", map.Title);
        Assert.Equal("Droga Raia", map.Markers.Single().Name);
        Assert.DoesNotContain(events, e => e.Name == "tool"); // the map itself is the visible result
        Assert.Equal("map", conversation.Messages[1].Segments[0].Kind);
    }

    private sealed class MapModel : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (!messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "show_map", new Dictionary<string, object?>
                {
                    ["title"] = "Farmácias perto do CEP",
                    ["centerLatitude"] = -23.5651,
                    ["centerLongitude"] = -46.6519,
                    ["markers"] = new[] { new { latitude = -23.5652, longitude = -46.6519, name = "Droga Raia" } },
                })]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "1 – Droga Raia.");
            }
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            await GetStreamingResponseAsync(messages, options, ct).ToChatResponseAsync(ct);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
