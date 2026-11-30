using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeoBrasil.Core.Clients;

public sealed record Municipality(
    string IbgeCode,
    string Name,
    string State,
    string Region,
    string? Mesoregion,
    string? Microregion,
    int? ImmediateRegionId,
    string? ImmediateRegion,
    string? IntermediateRegion);

public sealed record IndicatorValue(string Key, string Theme, string Indicator, string? Value, string? Unit, string? Year, string Source);

public sealed record MunicipalityIndicators(string IbgeCode, string? Name, IReadOnlyList<IndicatorValue> Indicators);

public sealed record RankedMunicipality(string IbgeCode, string Name, double Value, string Year);

public sealed record RankingResult(
    string State, string IndicatorKey, string Indicator, string? Unit, string Source,
    int MunicipalitiesInState, int MunicipalitiesWithData, IReadOnlyList<RankedMunicipality> Ranking);

public sealed record YearValue(string Year, double Value);

public sealed record IndicatorHistory(
    string IbgeCode, string? Name, string IndicatorKey, string Indicator, string? Unit, string Source, IReadOnlyList<YearValue> Series);

public sealed record IndicatorDefinition(int Id, string Key, string Theme, string Name, string? Unit, string Source);

/// <summary>
/// IBGE "servicodados" APIs: Localidades (territorial hierarchy) and Pesquisas/Indicadores (the data behind IBGE Cidades).
/// </summary>
public sealed class IbgeClient(HttpClient http)
{
    private const string BaseUrl = "https://servicodados.ibge.gov.br/api";

    /// <summary>Curated municipal indicators. IDs come from https://servicodados.ibge.gov.br/api/v1/pesquisas/{id}/indicadores.</summary>
    public static readonly IReadOnlyList<IndicatorDefinition> Indicators =
    [
        new(122232, "population_census", "Population", "Resident population (Census)", "people", "IBGE Censo Demográfico"),
        new(29171, "population_estimate", "Population", "Estimated population", "people", "IBGE Estimativas de População"),
        new(122230, "area_km2", "Population", "Territorial area", "km²", "IBGE Censo Demográfico"),
        new(122231, "population_density", "Population", "Population density", "inhabitants/km²", "IBGE Censo Demográfico"),
        new(122256, "median_age", "Population", "Median age", "years", "IBGE Censo Demográfico"),
        new(47001, "gdp_per_capita", "Economy & income", "GDP per capita", "R$", "IBGE PIB dos Municípios"),
        new(143558, "average_formal_wage", "Economy & income", "Average monthly wage of formal workers", "minimum wages", "IBGE Cadastro Central de Empresas"),
        new(60036, "employed_population_pct", "Economy & income", "Employed population (formal jobs / population)", "%", "IBGE Cidades"),
        new(143513, "companies", "Economy & income", "Active companies and organizations", "units", "IBGE Cadastro Central de Empresas"),
        new(60037, "low_income_population_pct", "Economy & income", "Population with household income per capita up to 1/2 minimum wage", "%", "IBGE Censo 2010"),
        new(60048, "transfers_share_of_revenue_pct", "Economy & income", "Current transfers as share of gross current revenue (fiscal dependency)", "%", "IBGE Cidades / Siconfi"),
        new(329756, "idhm", "Development", "Municipal Human Development Index (IDHM)", null, "PNUD / Atlas Brasil"),
        new(60045, "school_enrollment_6_14_pct", "Development", "School enrollment rate, ages 6-14", "%", "IBGE Censo Demográfico"),
        new(60041, "ideb_early_years", "Development", "IDEB – early years of elementary school", null, "INEP"),
        new(60042, "ideb_final_years", "Development", "IDEB – final years of elementary school", null, "INEP"),
        new(60033, "infant_mortality", "Development", "Infant mortality", "per 1,000 live births", "DATASUS"),
        new(122337, "adequate_sewage_pct", "Development", "Households with adequate sewage (sewer network or septic tank)", "%", "IBGE Censo Demográfico"),
    ];

    private List<Municipality>? _allMunicipalities;

    public async Task<Municipality?> GetMunicipalityAsync(string ibgeCode, CancellationToken ct = default)
    {
        var code = NormalizeCode(ibgeCode);
        using var response = await http.GetAsync($"{BaseUrl}/v1/localidades/municipios/{code}", ct);
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        // The endpoint returns [] (or {}) for unknown codes.
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("id", out _) ? ParseMunicipality(json) : null;
    }

    public async Task<IReadOnlyList<Municipality>> SearchMunicipalitiesAsync(string name, string? state = null, CancellationToken ct = default)
    {
        var all = await GetAllMunicipalitiesAsync(ct);
        var needle = Fold(name);
        return all
            .Where(m => state is null || m.State.Equals(state, StringComparison.OrdinalIgnoreCase))
            .Where(m => Fold(m.Name).Contains(needle))
            .OrderBy(m => Fold(m.Name) == needle ? 0 : 1)
            .ThenBy(m => m.Name)
            .Take(15)
            .ToList();
    }

    public async Task<IReadOnlyList<Municipality>> GetImmediateRegionMunicipalitiesAsync(int immediateRegionId, CancellationToken ct = default)
    {
        var items = await http.GetFromJsonAsync<JsonElement>($"{BaseUrl}/v1/localidades/regioes-imediatas/{immediateRegionId}/municipios", ct);
        return items.EnumerateArray().Select(ParseMunicipality).ToList();
    }

    public async Task<IReadOnlyList<MunicipalityIndicators>> GetIndicatorsAsync(IEnumerable<string> ibgeCodes, CancellationToken ct = default)
    {
        var codes = ibgeCodes.Select(NormalizeCode).Distinct().ToList();
        if (codes.Count == 0) return [];

        var ids = string.Join('|', Indicators.Select(i => i.Id));
        var localities = string.Join('|', codes);
        var url = $"{BaseUrl}/v1/pesquisas/indicadores/{ids}/resultados/{localities}";
        var raw = await http.GetFromJsonAsync<List<IndicatorResult>>(url, ct) ?? [];

        var definitions = Indicators.ToDictionary(i => i.Id);
        var names = await GetNamesAsync(codes, ct);

        return codes.Select(code =>
        {
            // The indicators API identifies municipalities by the 6-digit code (without the check digit).
            var shortCode = code[..6];
            var values = Indicators.Select(def =>
            {
                var series = raw.FirstOrDefault(r => r.Id == def.Id)?.Res
                    .FirstOrDefault(l => l.Localidade == shortCode)?.Res;
                var (year, value) = LatestValue(series);
                return new IndicatorValue(def.Key, def.Theme, def.Name, value, def.Unit, year, def.Source);
            }).ToList();
            return new MunicipalityIndicators(code, names.GetValueOrDefault(code), values);
        }).ToList();
    }

    public static IndicatorDefinition? FindIndicator(string key) =>
        Indicators.FirstOrDefault(i => i.Key.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ranks every municipality of a state by one indicator (latest year per city). The indicators API takes many
    /// localities per call, so the ~500 cities of a large state need only a handful of requests.
    /// </summary>
    public async Task<RankingResult> RankMunicipalitiesAsync(string state, IndicatorDefinition indicator, int top, bool ascending, CancellationToken ct = default)
    {
        var uf = state.Trim().ToUpperInvariant();
        var cities = (await GetAllMunicipalitiesAsync(ct)).Where(m => m.State == uf).ToList();
        if (cities.Count == 0)
            throw new ArgumentException($"Unknown state '{state}'. Use a 2-letter abbreviation such as RS, SP or BA.", nameof(state));

        var byShortCode = cities.ToDictionary(c => c.IbgeCode[..6]);
        var tasks = cities.Chunk(100).Select(async chunk =>
        {
            var url = $"{BaseUrl}/v1/pesquisas/indicadores/{indicator.Id}/resultados/{string.Join('|', chunk.Select(c => c.IbgeCode))}";
            return await http.GetFromJsonAsync<List<IndicatorResult>>(url, ct) ?? [];
        });
        var results = (await Task.WhenAll(tasks)).SelectMany(r => r).SelectMany(r => r.Res);

        var values = results
            .Select(r => (City: byShortCode.GetValueOrDefault(r.Localidade), Latest: LatestValue(r.Res)))
            .Where(x => x.City is not null && x.Latest.Value is not null)
            .Select(x => new RankedMunicipality(
                x.City!.IbgeCode, x.City.Name,
                double.Parse(x.Latest.Value!, CultureInfo.InvariantCulture), x.Latest.Year!))
            .ToList();

        var ordered = ascending ? values.OrderBy(v => v.Value) : values.OrderByDescending(v => v.Value);
        return new RankingResult(uf, indicator.Key, indicator.Name, indicator.Unit, indicator.Source,
            MunicipalitiesInState: cities.Count, MunicipalitiesWithData: values.Count,
            Ranking: ordered.Take(top).ToList());
    }

    /// <summary>Full time series of one indicator for one or more municipalities (all years IBGE publishes).</summary>
    public async Task<IReadOnlyList<IndicatorHistory>> GetIndicatorHistoryAsync(IEnumerable<string> ibgeCodes, IndicatorDefinition indicator, CancellationToken ct = default)
    {
        var codes = ibgeCodes.Select(NormalizeCode).Distinct().ToList();
        var url = $"{BaseUrl}/v1/pesquisas/indicadores/{indicator.Id}/resultados/{string.Join('|', codes)}";
        var raw = await http.GetFromJsonAsync<List<IndicatorResult>>(url, ct) ?? [];
        var names = await GetNamesAsync(codes, ct);

        return codes.Select(code =>
        {
            var series = raw.SelectMany(r => r.Res).FirstOrDefault(l => l.Localidade == code[..6])?.Res ?? [];
            var points = series
                .Where(kv => double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new YearValue(kv.Key, double.Parse(kv.Value!, CultureInfo.InvariantCulture)))
                .ToList();
            return new IndicatorHistory(code, names.GetValueOrDefault(code), indicator.Key, indicator.Name, indicator.Unit, indicator.Source, points);
        }).ToList();
    }

    /// <summary>Picks the most recent year that has an actual number (IBGE uses "-", "...", "X" for missing/suppressed).</summary>
    public static (string? Year, string? Value) LatestValue(Dictionary<string, string?>? series)
    {
        if (series is null) return (null, null);
        foreach (var (year, value) in series.OrderByDescending(kv => kv.Key, StringComparer.Ordinal))
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return (year, value);
        }
        return (null, null);
    }

    private async Task<Dictionary<string, string>> GetNamesAsync(List<string> codes, CancellationToken ct)
    {
        var all = await GetAllMunicipalitiesAsync(ct);
        return all.Where(m => codes.Contains(m.IbgeCode)).ToDictionary(m => m.IbgeCode, m => $"{m.Name} ({m.State})");
    }

    private async Task<List<Municipality>> GetAllMunicipalitiesAsync(CancellationToken ct)
    {
        if (_allMunicipalities is not null) return _allMunicipalities;
        var items = await http.GetFromJsonAsync<JsonElement>($"{BaseUrl}/v1/localidades/municipios", ct);
        _allMunicipalities = items.EnumerateArray().Select(ParseMunicipality).ToList();
        return _allMunicipalities;
    }

    public static string NormalizeCode(string ibgeCode)
    {
        var digits = new string(ibgeCode.Where(char.IsDigit).ToArray());
        if (digits.Length != 7)
            throw new ArgumentException($"IBGE municipality code must have 7 digits, got '{ibgeCode}'.", nameof(ibgeCode));
        return digits;
    }

    internal static Municipality ParseMunicipality(JsonElement m)
    {
        string? Str(JsonElement e, params string[] path)
        {
            foreach (var p in path)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e) || e.ValueKind == JsonValueKind.Null)
                    return null;
            }
            return e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
        }

        // Some municipalities (e.g. Boa Esperança do Norte/MT, created in 2023) have no microrregião; fall back to regiao-imediata.
        var state = Str(m, "microrregiao", "mesorregiao", "UF", "sigla") ?? Str(m, "regiao-imediata", "regiao-intermediaria", "UF", "sigla") ?? "?";
        var region = Str(m, "microrregiao", "mesorregiao", "UF", "regiao", "nome") ?? Str(m, "regiao-imediata", "regiao-intermediaria", "UF", "regiao", "nome") ?? "?";
        var immediateId = Str(m, "regiao-imediata", "id");

        return new Municipality(
            IbgeCode: Str(m, "id")!,
            Name: Str(m, "nome")!,
            State: state,
            Region: region,
            Mesoregion: Str(m, "microrregiao", "mesorregiao", "nome"),
            Microregion: Str(m, "microrregiao", "nome"),
            ImmediateRegionId: int.TryParse(immediateId, out var id) ? id : null,
            ImmediateRegion: Str(m, "regiao-imediata", "nome"),
            IntermediateRegion: Str(m, "regiao-imediata", "regiao-intermediaria", "nome"));
    }

    private static string Fold(string s)
    {
        var normalized = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Trim();
    }

    internal sealed record IndicatorResult(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("res")] List<LocalityResult> Res);

    internal sealed record LocalityResult(
        [property: JsonPropertyName("localidade")] string Localidade,
        [property: JsonPropertyName("res")] Dictionary<string, string?>? Res);
}
