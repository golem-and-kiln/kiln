using System.Text.Json.Serialization;

namespace DecompObserver.Models;

public sealed class BlueprintItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "Recomp Boilerplate";
    public List<string> Platforms { get; set; } = [];
    public string Genre { get; set; } = "";
    public string DonorGame { get; set; } = "";
    public string DonorPortRel { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<string> Checklist { get; set; } = [];
    public bool IsCustom { get; set; }
    public string PromptText { get; set; } = "";
    public string BodyMarkdown { get; set; } = "";
    public string RawMarkdown { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";

    public string PlatformsLabel
    {
        get
        {
            if (Platforms.Count == 0
                || Platforms.Any(p => string.Equals(p, "all", StringComparison.OrdinalIgnoreCase)))
            {
                return "All";
            }

            var norm = Platforms
                .Select(p => p.Trim().ToLowerInvariant())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (norm.Contains("n64") && norm.Contains("ps1") && norm.Contains("ps2") && norm.Contains("pc"))
            {
                return "All";
            }

            return string.Join(" · ", norm.Select(p => p.ToUpperInvariant()));
        }
    }
}

public sealed class AiBlueprintEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("platforms")]
    public List<string> Platforms { get; set; } = [];

    [JsonPropertyName("genre")]
    public string Genre { get; set; } = "";

    [JsonPropertyName("donor_game")]
    public string DonorGame { get; set; } = "";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonPropertyName("checklist_count")]
    public int ChecklistCount { get; set; }

    [JsonPropertyName("file_path")]
    public string FilePath { get; set; } = "";
}
