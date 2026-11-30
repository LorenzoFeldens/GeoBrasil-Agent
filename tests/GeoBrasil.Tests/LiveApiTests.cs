using GeoBrasil.Core.Clients;

namespace GeoBrasil.Tests;

/// <summary>
/// Calls the real public APIs (no keys needed) to catch format changes on their side. They are excluded from the
/// regular CI run and run nightly instead: dotnet test --filter "Category=Live".
/// </summary>
[Trait("Category", "Live")]
public class LiveApiTests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    [Fact]
    public async Task ViaCep_and_BrasilApi_resolve_a_known_cep()
    {
        var address = await new CepClient(Http).LookupAsync("01310-100");

        Assert.NotNull(address);
        Assert.Equal("SP", address.State);
        Assert.Equal("3550308", address.IbgeMunicipalityCode);
    }

    [Fact]
    public async Task Ibge_returns_the_municipality_profile()
    {
        var municipality = await new IbgeClient(Http).GetMunicipalityAsync("4316907");

        Assert.NotNull(municipality);
        Assert.Equal("Santa Maria", municipality.Name);
        Assert.Equal("RS", municipality.State);
        Assert.NotNull(municipality.ImmediateRegionId);
    }

    [Fact]
    public async Task Ibge_returns_indicators_with_values()
    {
        var result = await new IbgeClient(Http).GetIndicatorsAsync(["4316907"]);

        var indicators = Assert.Single(result).Indicators;
        Assert.NotEmpty(indicators);
        Assert.Contains(indicators, i => !string.IsNullOrWhiteSpace(i.Value));
    }
}
