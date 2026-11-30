using System.Net;
using GeoBrasil.Core.Clients;

namespace GeoBrasil.Tests;

public class CepClientTests
{
    private const string ViaCepPaulista = """
        {"cep":"01310-100","logradouro":"Avenida Paulista","complemento":"","bairro":"Bela Vista","localidade":"São Paulo",
         "uf":"SP","regiao":"Sudeste","ibge":"3550308","ddd":"11"}
        """;

    private const string BrasilApiPaulista = """
        {"cep":"01310100","state":"SP","city":"São Paulo","neighborhood":"Bela Vista","street":"Avenida Paulista",
         "ibge":{"city":"3550308","state":"35"},"location":{"type":"Point","coordinates":{"longitude":"-46.63611","latitude":"-23.5475"}}}
        """;

    [Theory]
    [InlineData("01310-100", "01310100")]
    [InlineData(" 01310100 ", "01310100")]
    [InlineData("01.310-100", "01310100")]
    public void Normalize_accepts_common_formats(string input, string expected) =>
        Assert.Equal(expected, CepClient.Normalize(input));

    [Theory]
    [InlineData("1310100")]
    [InlineData("013101000")]
    [InlineData("abc")]
    public void Normalize_rejects_wrong_length(string input) =>
        Assert.Throws<ArgumentException>(() => CepClient.Normalize(input));

    [Fact]
    public async Task Merges_ViaCep_address_with_BrasilApi_coordinates()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, ViaCepPaulista),
            ["https://brasilapi.com.br/"] = (HttpStatusCode.OK, BrasilApiPaulista),
        }, out _);

        var address = await new CepClient(http).LookupAsync("01310-100");

        Assert.NotNull(address);
        Assert.Equal("3550308", address.IbgeMunicipalityCode);
        Assert.Equal("Bela Vista", address.Neighborhood);
        Assert.Null(address.Complement); // blank strings become null
        Assert.Equal(-23.5475, address.Latitude);
        Assert.Equal("ViaCEP + BrasilAPI (coordinates)", address.Source);
    }

    [Theory]
    [InlineData("""{"erro": true}""")]
    [InlineData("""{"erro": "true"}""")]
    public async Task Falls_back_to_BrasilApi_when_ViaCep_reports_error(string viaCepBody)
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, viaCepBody),
            ["https://brasilapi.com.br/"] = (HttpStatusCode.OK, BrasilApiPaulista),
        }, out _);

        var address = await new CepClient(http).LookupAsync("01310100");

        Assert.NotNull(address);
        Assert.Equal("BrasilAPI", address.Source);
        Assert.Equal("3550308", address.IbgeMunicipalityCode);
    }

    [Fact]
    public async Task Returns_null_when_no_provider_knows_the_cep()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, """{"erro": true}"""),
            ["https://brasilapi.com.br/"] = (HttpStatusCode.NotFound, """{"message":"CEP não encontrado"}"""),
        }, out _);

        Assert.Null(await new CepClient(http).LookupAsync("99999999"));
    }
}

public class IbgeClientTests
{
    private const string MunicipalitiesList = """
        [
          {"id":3550308,"nome":"São Paulo","microrregiao":{"id":35061,"nome":"São Paulo","mesorregiao":{"id":3515,"nome":"Metropolitana de São Paulo","UF":{"id":35,"sigla":"SP","nome":"São Paulo","regiao":{"id":3,"sigla":"SE","nome":"Sudeste"}}}},
           "regiao-imediata":{"id":350001,"nome":"São Paulo","regiao-intermediaria":{"id":3501,"nome":"São Paulo","UF":{"id":35,"sigla":"SP","nome":"São Paulo","regiao":{"id":3,"sigla":"SE","nome":"Sudeste"}}}}},
          {"id":3548708,"nome":"São Bernardo do Campo","microrregiao":{"id":35063,"nome":"São Paulo","mesorregiao":{"id":3515,"nome":"Metropolitana de São Paulo","UF":{"id":35,"sigla":"SP","nome":"São Paulo","regiao":{"id":3,"sigla":"SE","nome":"Sudeste"}}}},
           "regiao-imediata":{"id":350001,"nome":"São Paulo","regiao-intermediaria":{"id":3501,"nome":"São Paulo","UF":{"id":35,"sigla":"SP","nome":"São Paulo","regiao":{"id":3,"sigla":"SE","nome":"Sudeste"}}}}},
          {"id":5101837,"nome":"Boa Esperança do Norte","microrregiao":null,
           "regiao-imediata":{"id":510007,"nome":"Sorriso","regiao-intermediaria":{"id":5102,"nome":"Sinop","UF":{"id":51,"sigla":"MT","nome":"Mato Grosso","regiao":{"id":5,"sigla":"CO","nome":"Centro-Oeste"}}}}}
        ]
        """;

    [Fact]
    public void LatestValue_skips_missing_markers_and_picks_most_recent_number()
    {
        var series = new Dictionary<string, string?> { ["2010"] = "31.6", ["2022"] = "-", ["2023"] = "...", ["2024"] = null };
        Assert.Equal(("2010", "31.6"), IbgeClient.LatestValue(series));
        Assert.Equal(((string?)null, (string?)null), IbgeClient.LatestValue(null));
    }

    [Theory]
    [InlineData("3550308", "3550308")]
    [InlineData("3.550.308", "3550308")]
    public void NormalizeCode_accepts_7_digits(string input, string expected) =>
        Assert.Equal(expected, IbgeClient.NormalizeCode(input));

    [Fact]
    public void NormalizeCode_rejects_6_digit_codes() =>
        Assert.Throws<ArgumentException>(() => IbgeClient.NormalizeCode("355030"));

    [Fact]
    public async Task Search_is_accent_insensitive_and_handles_municipalities_without_microregion()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://servicodados.ibge.gov.br/api/v1/localidades/municipios"] = (HttpStatusCode.OK, MunicipalitiesList),
        }, out _);
        var ibge = new IbgeClient(http);

        var saoPaulo = await ibge.SearchMunicipalitiesAsync("sao paulo");
        Assert.Equal("São Paulo", saoPaulo[0].Name); // exact match ranks first
        Assert.Equal(350001, saoPaulo[0].ImmediateRegionId);

        var boaEsperanca = Assert.Single(await ibge.SearchMunicipalitiesAsync("esperanca", "MT"));
        Assert.Equal("MT", boaEsperanca.State);
        Assert.Equal("Centro-Oeste", boaEsperanca.Region);
        Assert.Null(boaEsperanca.Microregion);
    }

    [Fact]
    public async Task Indicators_map_6_digit_locality_codes_back_to_7_digit_codes()
    {
        var results = """
            [{"id":47001,"res":[
                {"localidade":"355030","res":{"2022":"82606.43","2023":"93156.23"}},
                {"localidade":"354870","res":{"2023":"68000.10"}}]},
             {"id":143558,"res":[{"localidade":"355030","res":{"2024":"4.0"}}]}]
            """;
        var http = FakeHttp.Client(new()
        {
            ["https://servicodados.ibge.gov.br/api/v1/pesquisas/indicadores/"] = (HttpStatusCode.OK, results),
            ["https://servicodados.ibge.gov.br/api/v1/localidades/municipios"] = (HttpStatusCode.OK, MunicipalitiesList),
        }, out var handler);

        var data = await new IbgeClient(http).GetIndicatorsAsync(["3550308", "3548708"]);

        Assert.Contains(handler.Requests, u => u.EndsWith("/resultados/3550308|3548708"));
        var sp = data.Single(d => d.IbgeCode == "3550308");
        Assert.Equal("São Paulo (SP)", sp.Name);
        var gdp = sp.Indicators.Single(i => i.Indicator == "GDP per capita");
        Assert.Equal(("2023", "93156.23"), (gdp.Year, gdp.Value));

        var sbc = data.Single(d => d.IbgeCode == "3548708");
        Assert.Equal("68000.10", sbc.Indicators.Single(i => i.Indicator == "GDP per capita").Value);
        Assert.Null(sbc.Indicators.Single(i => i.Indicator == "Average monthly wage of formal workers").Value);
    }
}
