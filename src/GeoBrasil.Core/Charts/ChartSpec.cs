using System.ComponentModel;

namespace GeoBrasil.Core.Charts;

[Description("One data series of a chart.")]
public sealed record ChartSeries(
    [property: Description("Series name, shown in the legend, e.g. 'População 2022'")] string Label,
    [property: Description("One number per label, in the same order as the labels")] double[] Data);

/// <summary>A chart the agent asks the UI to draw. The page renders it with Chart.js.</summary>
public sealed record ChartSpec(
    string Type,
    string Title,
    string[] Labels,
    ChartSeries[] Series,
    string? Unit = null,
    string? XAxisLabel = null,
    string? YAxisLabel = null,
    string? Source = null)
{
    /// <summary>Supported chart types and when to use them (also shown to the model in the tool description).</summary>
    public static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>
    {
        ["bar"] = "vertical bars – compare a few categories",
        ["horizontal_bar"] = "horizontal bars – rankings and long city names (best for top-N lists)",
        ["stacked_bar"] = "stacked vertical bars – parts of a total per category (2+ series)",
        ["line"] = "lines – change over time (labels are years)",
        ["area"] = "filled line – a single quantity over time",
        ["pie"] = "pie – shares of a whole, max 8 slices, one series",
        ["doughnut"] = "doughnut – shares of a whole, max 8 slices, one series",
        ["radar"] = "radar – profile of 1–4 cities across several indicators on comparable scales",
    };

    private const int MaxLabels = 40;
    private const int MaxSeries = 6;

    /// <summary>Returns a list of problems; empty when the spec can be drawn.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Types.ContainsKey(Type))
            errors.Add($"Unknown chart type '{Type}'. Use one of: {string.Join(", ", Types.Keys)}.");
        if (string.IsNullOrWhiteSpace(Title))
            errors.Add("Title is required.");
        if (Labels is null || Labels.Length == 0 || Labels.Length > MaxLabels)
            errors.Add($"Provide between 1 and {MaxLabels} labels.");
        if (Series is null || Series.Length == 0 || Series.Length > MaxSeries)
            errors.Add($"Provide between 1 and {MaxSeries} series.");
        if (errors.Count > 0) return errors;

        foreach (var s in Series)
        {
            if (s.Data is null || s.Data.Length != Labels.Length)
                errors.Add($"Series '{s.Label}' has {s.Data?.Length ?? 0} values but there are {Labels.Length} labels.");
            else if (s.Data.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
                errors.Add($"Series '{s.Label}' contains a value that is not a finite number.");
        }

        if (Type is "pie" or "doughnut")
        {
            if (Series.Length != 1) errors.Add($"A {Type} chart takes exactly one series.");
            if (Labels.Length > 8) errors.Add($"A {Type} chart takes at most 8 slices; group the rest into 'Outros' or use horizontal_bar.");
            if (Series.Any(s => s.Data?.Any(v => v < 0) == true)) errors.Add($"A {Type} chart can't show negative values.");
        }
        if (Type == "radar" && Labels.Length < 3)
            errors.Add("A radar chart needs at least 3 labels (axes).");
        if (Type == "stacked_bar" && Series.Length < 2)
            errors.Add("A stacked_bar chart needs at least 2 series; use bar for one series.");

        return errors;
    }
}
