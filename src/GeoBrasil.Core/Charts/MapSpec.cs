using System.ComponentModel;

namespace GeoBrasil.Core.Charts;

[Description("A place to mark on the map.")]
public sealed record MapMarker(
    [property: Description("Latitude")] double Latitude,
    [property: Description("Longitude")] double Longitude,
    [property: Description("Name shown in the legend under the map")] string Name);

/// <summary>A map the agent asks the web page to show: a red pin at the center plus up to 15 labeled markers.</summary>
public sealed record MapSpec(string Title, double CenterLatitude, double CenterLongitude, int Zoom, MapMarker[] Markers)
{
    public const int MaxMarkers = 15;

    /// <summary>Static Maps marker labels are single characters: 1–9, then A–F.</summary>
    public static string MarkerLabel(int index) => index < 9 ? (index + 1).ToString() : ((char)('A' + index - 9)).ToString();

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Title)) errors.Add("Title is required.");
        if (!InBrazilishBounds(CenterLatitude, CenterLongitude)) errors.Add("Center must be a valid latitude/longitude.");
        if (Zoom is < 3 or > 20) errors.Add("Zoom must be between 3 (country) and 20 (building); 15 shows a neighborhood.");
        if (Markers is null || Markers.Length > MaxMarkers) errors.Add($"Provide at most {MaxMarkers} markers.");
        else if (Markers.Any(m => !InBrazilishBounds(m.Latitude, m.Longitude))) errors.Add("Every marker needs a valid latitude/longitude.");
        return errors;
    }

    private static bool InBrazilishBounds(double lat, double lng) =>
        double.IsFinite(lat) && double.IsFinite(lng) && lat is >= -90 and <= 90 && lng is >= -180 and <= 180;
}
