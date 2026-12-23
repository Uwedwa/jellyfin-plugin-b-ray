using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Xml.Serialization;

namespace Jellyfin.Plugin.XRay.Models;

public class XRayActor
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("character")]
    public string? Character { get; set; }

    [JsonPropertyName("image_url")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonIgnore]
    [XmlIgnore]
    public string? TmdbId { get; set; }
}

public class XRayMusic
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("cover_url")]
    public string? CoverUrl { get; set; }

    [JsonPropertyName("shazam_url")]
    public string? ShazamUrl { get; set; }
}

public class XRaySceneEntry
{
    [JsonPropertyName("bucket_seconds")]
    public int BucketSeconds { get; set; }

    [JsonPropertyName("actors")]
    public List<XRayActor> Actors { get; set; } = new();

    [JsonPropertyName("music")]
    public XRayMusic? Music { get; set; }

    [JsonPropertyName("music_checked")]
    public bool MusicChecked { get; set; }

    [JsonPropertyName("face_checked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FaceChecked { get; set; }
}

[XmlRoot("XRayData")]
public class XRaySidecarData
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("model_version")]
    public string ModelVersion { get; set; } = "buffalo_l";

    public string ItemId { get; set; } = string.Empty;

    public string ItemName { get; set; } = string.Empty;

    public List<XRaySceneEntry> Scenes { get; set; } = new();
}

public class XRayAnalyzeResponse
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("cached")]
    public bool Cached { get; set; }

    [JsonPropertyName("exact")]
    public bool Exact { get; set; }

    [JsonPropertyName("music_checked")]
    public bool MusicChecked { get; set; }

    [JsonPropertyName("position_seconds")]
    public int PositionSeconds { get; set; }

    [JsonPropertyName("item_id")]
    public string? ItemId { get; set; }

    [JsonPropertyName("item_name")]
    public string? ItemName { get; set; }

    [JsonPropertyName("series_name")]
    public string? SeriesName { get; set; }

    [JsonPropertyName("episode_label")]
    public string? EpisodeLabel { get; set; }

    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    [JsonPropertyName("logo_item_id")]
    public string? LogoItemId { get; set; }

    [JsonPropertyName("actors")]
    public List<XRayActor> Actors { get; set; } = new();

    [JsonPropertyName("all_cast")]
    public List<XRayActor> AllCast { get; set; } = new();

    [JsonPropertyName("music")]
    public XRayMusic? Music { get; set; }

    [JsonPropertyName("cooldown_seconds")]
    public int CooldownSeconds { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}
