using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GeoBrasil.Core.Clients;

public sealed record ProgramMonth(string Program, string Description, string Month, decimal Amount, int Beneficiaries);

public sealed record SocialProgramsResult(string IbgeCode, string? Municipality, string Month, IReadOnlyList<ProgramMonth> Programs, string Source);

public sealed record AmountByCategory(string Category, decimal Amount, int Records);

public sealed record TransfersResult(
    string IbgeCode, string Month, decimal Total, int Records, bool Truncated,
    IReadOnlyList<AmountByCategory> ByArea, IReadOnlyList<AmountByCategory> ByType, string Source);

public sealed record AgreementSummary(
    string? Object, string? Agency, string? Status, decimal Value, decimal Released, string? Start, string? End);

public sealed record AgreementsResult(
    string IbgeCode, string From, string To, int Count, bool Truncated, decimal TotalValue, decimal TotalReleased,
    IReadOnlyList<AmountByCategory> ByStatus, IReadOnlyList<AgreementSummary> Largest, string Source);

/// <summary>Raised when the Portal rejects a request (bad key, rate limit); the message is safe to show the model.</summary>
public sealed class TransparenciaException(string message) : Exception(message);

/// <summary>
/// Portal da Transparência (CGU) API: federal social programs, transfers and agreements (convênios) per municipality.
/// Needs a free key (header <c>chave-api-dados</c>), from https://portaldatransparencia.gov.br/api-de-dados/cadastrar-email.
/// </summary>
public sealed class TransparenciaClient(HttpClient http, string apiKey, Func<DateOnly>? today = null)
{
    private const string BaseUrl = "https://api.portaldatransparencia.gov.br/api-de-dados";
    private const string Source = "Portal da Transparência (CGU)";
    private const int MaxTransferPages = 10;
    private const int MaxAgreementPages = 5;

    private static readonly (string Program, string Path)[] SocialPrograms =
    [
        ("Novo Bolsa Família", "novo-bolsa-familia-por-municipio"),
        ("BPC", "bpc-por-municipio"),
        ("Pé-de-Meia", "pe-de-meia-por-municipio"),
    ];

    private DateOnly Today => today?.Invoke() ?? DateOnly.FromDateTime(DateTime.Today);

    /// <summary>
    /// Social program payments in a month. Without a month, walks back from last month until Bolsa Família data
    /// shows up (the Portal publishes with a lag of one or two months).
    /// </summary>
    public async Task<SocialProgramsResult> GetSocialProgramsAsync(string ibgeCode, string? month, CancellationToken ct = default)
    {
        var code = IbgeClient.NormalizeCode(ibgeCode);
        var months = month is null
            ? Enumerable.Range(1, 6).Select(i => Today.AddMonths(-i).ToString("yyyyMM", CultureInfo.InvariantCulture))
            : [NormalizeMonth(month)];

        foreach (var m in months)
        {
            var results = await Task.WhenAll(SocialPrograms.Select(async p =>
                (p.Program, Items: await GetPageAsync($"{p.Path}?mesAno={m}&codigoIbge={code}&pagina=1", ct))));

            var programs = results
                .SelectMany(r => r.Items.EnumerateArray().Select(item => new ProgramMonth(
                    r.Program,
                    Str(item, "tipo", "descricao") ?? r.Program,
                    m,
                    Decimal(item, "valor"),
                    item.TryGetProperty("quantidadeBeneficiados", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 0)))
                .ToList();

            if (programs.Count > 0)
            {
                var name = results.SelectMany(r => r.Items.EnumerateArray()).Select(i => Str(i, "municipio", "nomeIBGE")).FirstOrDefault(n => n is not null);
                return new SocialProgramsResult(code, name, FormatMonth(m), programs, Source);
            }
        }

        return new SocialProgramsResult(code, null, month is null ? "últimos 6 meses" : FormatMonth(NormalizeMonth(month)), [], Source);
    }

    /// <summary>Federal transfers to the municipality in one month, grouped by government area (função) and type.</summary>
    public async Task<TransfersResult> GetTransfersAsync(string ibgeCode, string month, CancellationToken ct = default)
    {
        var code = IbgeClient.NormalizeCode(ibgeCode);
        var m = NormalizeMonth(month);

        var items = new List<JsonElement>();
        var truncated = false;
        for (var page = 1; page <= MaxTransferPages; page++)
        {
            var batch = await GetPageAsync($"despesas/transferencias?mesAno={m}&codigoIbge={code}&pagina={page}", ct);
            if (batch.GetArrayLength() == 0) break;
            items.AddRange(batch.EnumerateArray());
            if (page == MaxTransferPages) truncated = true;
        }

        var rows = items.Select(i => (
            Area: Str(i, "funcao", "descricao") ?? "Não informado",
            Type: Str(i, "tipoTransferencia") ?? "Não informado",
            Value: Decimal(i, "valor"))).ToList();

        return new TransfersResult(code, FormatMonth(m), rows.Sum(r => r.Value), rows.Count, truncated,
            Group(rows.Select(r => (r.Area, r.Value))), Group(rows.Select(r => (r.Type, r.Value))), Source);
    }

    /// <summary>Federal agreements (convênios) with the municipality whose reference date falls in a period.</summary>
    public async Task<AgreementsResult> GetAgreementsAsync(string ibgeCode, int years, CancellationToken ct = default)
    {
        var code = IbgeClient.NormalizeCode(ibgeCode);
        var to = Today;
        var from = to.AddYears(-Math.Clamp(years, 1, 10));
        var range = $"dataInicial={from:dd'/'MM'/'yyyy}&dataFinal={to:dd'/'MM'/'yyyy}";

        var items = new List<JsonElement>();
        var truncated = false;
        for (var page = 1; page <= MaxAgreementPages; page++)
        {
            var batch = await GetPageAsync($"convenios?codigoIBGE={code}&{range}&pagina={page}", ct);
            if (batch.GetArrayLength() == 0) break;
            items.AddRange(batch.EnumerateArray());
            if (page == MaxAgreementPages) truncated = true;
        }

        var agreements = items.Select(i => new AgreementSummary(
            Object: Truncate(Str(i, "dimConvenio", "objeto"), 220),
            Agency: Str(i, "orgao", "nome"),
            Status: Str(i, "situacao"),
            Value: Decimal(i, "valor"),
            Released: Decimal(i, "valorLiberado"),
            Start: Str(i, "dataInicioVigencia"),
            End: Str(i, "dataFinalVigencia"))).ToList();

        return new AgreementsResult(code, from.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), to.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            agreements.Count, truncated, agreements.Sum(a => a.Value), agreements.Sum(a => a.Released),
            Group(agreements.Select(a => (a.Status ?? "Não informada", a.Value))),
            agreements.OrderByDescending(a => a.Value).Take(5).ToList(), Source);
    }

    private async Task<JsonElement> GetPageAsync(string pathAndQuery, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/{pathAndQuery}");
        request.Headers.Add("chave-api-dados", apiKey);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new TransparenciaException("Portal da Transparência rejected the API key (PORTAL_TRANSPARENCIA_API_KEY).");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new TransparenciaException("Portal da Transparência rate limit reached; try again in a minute.");
        if (!response.IsSuccessStatusCode)
            throw new TransparenciaException($"Portal da Transparência returned {(int)response.StatusCode}.");

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.ValueKind == JsonValueKind.Array ? json : JsonDocument.Parse("[]").RootElement;
    }

    /// <summary>Accepts "2025-09", "09/2025", "202509" → "202509".</summary>
    public static string NormalizeMonth(string month)
    {
        var digits = new string(month.Where(char.IsDigit).ToArray());
        if (digits.Length == 6)
        {
            // "09/2025" → "092025" → reorder
            var asYearFirst = digits;
            if (int.Parse(digits[..2]) <= 12 && int.Parse(digits[2..]) > 1900) asYearFirst = digits[2..] + digits[..2];
            var y = int.Parse(asYearFirst[..4]);
            var mo = int.Parse(asYearFirst[4..]);
            if (y is > 1990 and < 2100 && mo is >= 1 and <= 12) return asYearFirst;
        }
        throw new ArgumentException($"Month must look like 2025-09 (got '{month}').", nameof(month));
    }

    private static string FormatMonth(string yyyymm) => $"{yyyymm[4..]}/{yyyymm[..4]}";

    private static IReadOnlyList<AmountByCategory> Group(IEnumerable<(string Key, decimal Value)> rows) =>
        rows.GroupBy(r => r.Key)
            .Select(g => new AmountByCategory(g.Key, g.Sum(r => r.Value), g.Count()))
            .OrderByDescending(g => g.Amount)
            .ToList();

    /// <summary>The Portal mixes JSON numbers and pt-BR strings ("1.234,56") for money.</summary>
    internal static decimal Decimal(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDecimal();
        if (v.ValueKind != JsonValueKind.String) return 0;
        var s = v.GetString()!.Replace("R$", "").Trim();
        var culture = s.Contains(',') ? CultureInfo.GetCultureInfo("pt-BR") : CultureInfo.InvariantCulture;
        return decimal.TryParse(s, NumberStyles.Number, culture, out var d) ? d : 0;
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";
}
