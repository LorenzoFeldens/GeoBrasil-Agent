using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace GeoBrasil.Core.Clients;

public sealed record CepAddress(
    string Cep,
    string? Street,
    string? Complement,
    string? Neighborhood,
    string City,
    string State,
    string? Region,
    string IbgeMunicipalityCode,
    string? Ddd,
    double? Latitude,
    double? Longitude,
    string Source);

/// <summary>
/// Resolves a CEP using ViaCEP (address + IBGE code) and BrasilAPI (coordinates, and fallback when ViaCEP fails).
/// </summary>
public sealed class CepClient(HttpClient http)
{
    public static string Normalize(string cep)
    {
        var digits = new string(cep.Where(char.IsDigit).ToArray());
        if (digits.Length != 8)
            throw new ArgumentException($"CEP must have 8 digits, got '{cep}'.", nameof(cep));
        return digits;
    }

    public async Task<CepAddress?> LookupAsync(string cep, CancellationToken ct = default)
    {
        var digits = Normalize(cep);

        var viaCepTask = TryGetAsync<ViaCepResponse>($"https://viacep.com.br/ws/{digits}/json/", ct);
        var brasilApiTask = TryGetAsync<BrasilApiCepResponse>($"https://brasilapi.com.br/api/cep/v2/{digits}", ct);
        await Task.WhenAll(viaCepTask, brasilApiTask);

        var via = viaCepTask.Result is { Erro: null or false, Ibge: not null } v ? v : null;
        var brasil = brasilApiTask.Result is { City: not null } b ? b : null;

        double? lat = ParseCoord(brasil?.Location?.Coordinates?.Latitude);
        double? lon = ParseCoord(brasil?.Location?.Coordinates?.Longitude);

        if (via is not null)
        {
            return new CepAddress(
                Cep: digits,
                Street: Blank(via.Logradouro),
                Complement: Blank(via.Complemento),
                Neighborhood: Blank(via.Bairro),
                City: via.Localidade!,
                State: via.Uf!,
                Region: Blank(via.Regiao),
                IbgeMunicipalityCode: via.Ibge!,
                Ddd: Blank(via.Ddd),
                Latitude: lat,
                Longitude: lon,
                Source: brasil is null ? "ViaCEP" : "ViaCEP + BrasilAPI (coordinates)");
        }

        if (brasil?.Ibge?.City is not null)
        {
            return new CepAddress(
                Cep: digits,
                Street: Blank(brasil.Street),
                Complement: null,
                Neighborhood: Blank(brasil.Neighborhood),
                City: brasil.City!,
                State: brasil.State!,
                Region: null,
                IbgeMunicipalityCode: brasil.Ibge.City,
                Ddd: null,
                Latitude: lat,
                Longitude: lon,
                Source: "BrasilAPI");
        }

        return null;
    }

    private async Task<T?> TryGetAsync<T>(string url, CancellationToken ct) where T : class
    {
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static double? ParseCoord(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    private sealed record ViaCepResponse(
        string? Logradouro, string? Complemento, string? Bairro, string? Localidade,
        string? Uf, string? Regiao, string? Ibge, string? Ddd,
        [property: JsonConverter(typeof(LenientBoolConverter))] bool? Erro);

    private sealed record BrasilApiCepResponse(
        string? State, string? City, string? Neighborhood, string? Street,
        BrasilApiIbge? Ibge, BrasilApiLocation? Location);

    private sealed record BrasilApiIbge(string? City, string? State);
    private sealed record BrasilApiLocation(BrasilApiCoordinates? Coordinates);
    private sealed record BrasilApiCoordinates(string? Latitude, string? Longitude);

    /// <summary>ViaCEP has returned "erro": true and "erro": "true" over time; accept both.</summary>
    private sealed class LenientBoolConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                System.Text.Json.JsonTokenType.True => true,
                System.Text.Json.JsonTokenType.False => false,
                System.Text.Json.JsonTokenType.String => bool.TryParse(reader.GetString(), out var b) && b,
                _ => null,
            };

        public override void Write(System.Text.Json.Utf8JsonWriter writer, bool? value, System.Text.Json.JsonSerializerOptions options) =>
            writer.WriteBooleanValue(value ?? false);
    }
}
