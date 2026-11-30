using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace GeoBrasil.Core.Clients;

public sealed record GeocodeResult(
    string FormattedAddress, double Latitude, double Longitude, string LocationType,
    string? Neighborhood, string? City, string? State, string? PostalCode);

public sealed record NearbyPlace(
    string Name, string? Address, double Latitude, double Longitude, int DistanceMeters,
    double? Rating, int? RatingCount, string? Type);

public sealed record RouteResult(
    string TravelMode, int DistanceMeters, int DurationSeconds, string? DistanceText, string? DurationText);

/// <summary>Raised when Google rejects a request (missing API, bad key, quota); the message is safe to show the model.</summary>
public sealed class GoogleMapsException(string message) : Exception(message);

/// <summary>
/// Google Maps Platform: Geocoding API, Places API (New) nearby search, Routes API and Maps Static API.
/// The key comes from configuration (GOOGLE_MAPS_API_KEY) and never leaves the server.
/// </summary>
public sealed class GoogleMapsClient(HttpClient http, string apiKey)
{
    /// <summary>Place categories the agent can ask for, mapped to Places API (New) types.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Categories = new Dictionary<string, string[]>
    {
        ["schools"] = ["school", "primary_school", "secondary_school", "preschool"],
        ["universities"] = ["university"],
        ["hospitals"] = ["hospital"],
        ["health_clinics"] = ["doctor", "medical_lab", "dental_clinic"],
        ["pharmacies"] = ["pharmacy", "drugstore"],
        ["supermarkets"] = ["supermarket", "grocery_store"],
        ["public_transport"] = ["bus_station", "subway_station", "train_station", "transit_station", "light_rail_station"],
        ["parks"] = ["park"],
        ["restaurants"] = ["restaurant"],
        ["banks"] = ["bank", "atm"],
        ["police"] = ["police"],
        ["gyms"] = ["gym"],
        ["shopping"] = ["shopping_mall"],
    };

    public static readonly IReadOnlyDictionary<string, string> TravelModes = new Dictionary<string, string>
    {
        ["driving"] = "DRIVE",
        ["transit"] = "TRANSIT",
        ["walking"] = "WALK",
        ["bicycling"] = "BICYCLE",
    };

    public async Task<GeocodeResult?> GeocodeAsync(string address, CancellationToken ct = default)
    {
        var url = "https://maps.googleapis.com/maps/api/geocode/json" +
                  $"?address={Uri.EscapeDataString(address)}&region=br&language=pt-BR&key={Uri.EscapeDataString(apiKey)}";
        var json = await http.GetFromJsonAsync<JsonElement>(url, ct);

        var status = json.GetProperty("status").GetString();
        if (status == "ZERO_RESULTS") return null;
        if (status != "OK")
            throw new GoogleMapsException($"Geocoding API: {status}. {Str(json, "error_message")}".Trim());

        var first = json.GetProperty("results")[0];
        var location = first.GetProperty("geometry").GetProperty("location");
        string? Component(string type) => first.GetProperty("address_components").EnumerateArray()
            .FirstOrDefault(c => c.GetProperty("types").EnumerateArray().Any(t => t.GetString() == type))
            is { ValueKind: JsonValueKind.Object } c ? c.GetProperty(type == "administrative_area_level_1" ? "short_name" : "long_name").GetString() : null;

        return new GeocodeResult(
            first.GetProperty("formatted_address").GetString()!,
            location.GetProperty("lat").GetDouble(),
            location.GetProperty("lng").GetDouble(),
            first.GetProperty("geometry").GetProperty("location_type").GetString()!,
            Component("sublocality_level_1") ?? Component("sublocality") ?? Component("neighborhood"),
            Component("administrative_area_level_2"),
            Component("administrative_area_level_1"),
            Component("postal_code"));
    }

    public async Task<IReadOnlyList<NearbyPlace>> FindNearbyAsync(
        double latitude, double longitude, string category, int radiusMeters, int maxResults, CancellationToken ct = default)
    {
        if (!Categories.TryGetValue(category, out var types))
            throw new ArgumentException($"Unknown category '{category}'. Use one of: {string.Join(", ", Categories.Keys)}.");

        var body = new
        {
            includedTypes = types,
            maxResultCount = Math.Clamp(maxResults, 1, 20),
            rankPreference = "DISTANCE",
            languageCode = "pt-BR",
            regionCode = "BR",
            locationRestriction = new { circle = new { center = new { latitude, longitude }, radius = (double)Math.Clamp(radiusMeters, 100, 50_000) } },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://places.googleapis.com/v1/places:searchNearby")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-Goog-Api-Key", apiKey);
        request.Headers.Add("X-Goog-FieldMask",
            "places.displayName,places.formattedAddress,places.location,places.rating,places.userRatingCount,places.primaryTypeDisplayName");

        var json = await SendAsync(request, "Places API", ct);
        if (!json.TryGetProperty("places", out var places)) return [];

        return places.EnumerateArray().Select(p =>
        {
            var loc = p.GetProperty("location");
            var lat = loc.GetProperty("latitude").GetDouble();
            var lng = loc.GetProperty("longitude").GetDouble();
            return new NearbyPlace(
                Name: p.GetProperty("displayName").GetProperty("text").GetString()!,
                Address: Str(p, "formattedAddress"),
                Latitude: lat, Longitude: lng,
                DistanceMeters: (int)Math.Round(HaversineMeters(latitude, longitude, lat, lng)),
                Rating: p.TryGetProperty("rating", out var r) ? r.GetDouble() : null,
                RatingCount: p.TryGetProperty("userRatingCount", out var n) ? n.GetInt32() : null,
                Type: p.TryGetProperty("primaryTypeDisplayName", out var t) ? Str(t, "text") : null);
        }).OrderBy(p => p.DistanceMeters).ToList();
    }

    public async Task<RouteResult?> ComputeRouteAsync(string origin, string destination, string mode, CancellationToken ct = default)
    {
        if (!TravelModes.TryGetValue(mode, out var travelMode))
            throw new ArgumentException($"Unknown travel mode '{mode}'. Use one of: {string.Join(", ", TravelModes.Keys)}.");

        var body = new Dictionary<string, object>
        {
            ["origin"] = new { address = origin },
            ["destination"] = new { address = destination },
            ["travelMode"] = travelMode,
            ["languageCode"] = "pt-BR",
            ["regionCode"] = "BR",
            ["units"] = "METRIC",
        };
        if (travelMode == "DRIVE") body["routingPreference"] = "TRAFFIC_AWARE";

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://routes.googleapis.com/directions/v2:computeRoutes")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("X-Goog-Api-Key", apiKey);
        request.Headers.Add("X-Goog-FieldMask", "routes.distanceMeters,routes.duration,routes.localizedValues");

        var json = await SendAsync(request, "Routes API", ct);
        if (!json.TryGetProperty("routes", out var routes) || routes.GetArrayLength() == 0) return null;

        var route = routes[0];
        var duration = route.GetProperty("duration").GetString()!.TrimEnd('s');
        route.TryGetProperty("localizedValues", out var localized);
        return new RouteResult(
            mode,
            route.TryGetProperty("distanceMeters", out var d) ? d.GetInt32() : 0,
            (int)double.Parse(duration, CultureInfo.InvariantCulture),
            localized.ValueKind == JsonValueKind.Object && localized.TryGetProperty("distance", out var dt) ? Str(dt, "text") : null,
            localized.ValueKind == JsonValueKind.Object && localized.TryGetProperty("duration", out var du) ? Str(du, "text") : null);
    }

    /// <summary>Fetches a Maps Static API image for a validated map spec. Used by the web app's image proxy.</summary>
    public async Task<(byte[] Bytes, string ContentType)> GetStaticMapAsync(Charts.MapSpec map, CancellationToken ct = default)
    {
        var url = new StringBuilder("https://maps.googleapis.com/maps/api/staticmap?size=640x400&scale=2&language=pt-BR&region=BR");
        url.Append(CultureInfo.InvariantCulture, $"&center={map.CenterLatitude:0.######},{map.CenterLongitude:0.######}");
        url.Append(CultureInfo.InvariantCulture, $"&zoom={map.Zoom}");
        url.Append(CultureInfo.InvariantCulture, $"&markers={Uri.EscapeDataString($"color:red|{map.CenterLatitude:0.######},{map.CenterLongitude:0.######}")}");
        foreach (var (marker, i) in map.Markers.Select((m, i) => (m, i)))
        {
            var label = Charts.MapSpec.MarkerLabel(i);
            url.Append(CultureInfo.InvariantCulture,
                $"&markers={Uri.EscapeDataString($"size:mid|color:0x2a78d6|label:{label}|{marker.Latitude:0.######},{marker.Longitude:0.######}")}");
        }
        url.Append("&key=").Append(Uri.EscapeDataString(apiKey));

        using var response = await http.GetAsync(url.ToString(), ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/png";
        if (!response.IsSuccessStatusCode || !contentType.StartsWith("image/"))
            throw new GoogleMapsException($"Maps Static API returned {(int)response.StatusCode}: {Encoding.UTF8.GetString(bytes).Trim()}");
        return (bytes, contentType);
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, string api, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? Str(e, "message") : null;
            throw new GoogleMapsException($"{api} returned {(int)response.StatusCode}: {message ?? "unknown error"}");
        }
        return json;
    }

    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6_371_000;
        double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
