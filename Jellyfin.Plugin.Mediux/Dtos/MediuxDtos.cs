using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Mediux.Dtos;

internal sealed class ApiResponse<T>
{
    [JsonPropertyName("data")]
    public T? Data { get; set; }
}

internal sealed class TitleDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("externalIds")]
    public ExternalIdsDto? ExternalIds { get; set; }

    /// <summary>Gets or sets the collection a movie belongs to.</summary>
    [JsonPropertyName("collection")]
    public CollectionRefDto? Collection { get; set; }
}

internal sealed class CollectionRefDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }
}

internal sealed class ExternalIdsDto
{
    [JsonPropertyName("tmdb")]
    public string? Tmdb { get; set; }
}

internal sealed class IndexChunkDto
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

internal sealed class CollectionIndexDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("hasSets")]
    public bool HasSets { get; set; }
}

internal sealed class SetDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("creator")]
    public CreatorDto? Creator { get; set; }

    [JsonPropertyName("updatedAt")]
    public string? UpdatedAt { get; set; }

    [JsonPropertyName("downloadAverage")]
    public double? DownloadAverage { get; set; }

    /// <summary>Gets or sets the artwork tree; only present on show set details.</summary>
    [JsonPropertyName("show")]
    public ShowArtworkDto? Show { get; set; }
}

internal sealed class CreatorDto
{
    [JsonPropertyName("username")]
    public string? Username { get; set; }
}

internal sealed class AssetDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("extension")]
    public string? Extension { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("updatedAt")]
    public string? UpdatedAt { get; set; }

    /// <summary>Gets or sets the owning set; only present on title asset lists.</summary>
    [JsonPropertyName("set")]
    public SetRefDto? Set { get; set; }
}

internal sealed class SetRefDto
{
    [JsonPropertyName("id")]
    public long Id { get; set; }
}

internal sealed class TitleAssetsDto
{
    [JsonPropertyName("posters")]
    public List<AssetDto>? Posters { get; set; }

    [JsonPropertyName("backdrops")]
    public List<AssetDto>? Backdrops { get; set; }

    [JsonPropertyName("logos")]
    public List<AssetDto>? Logos { get; set; }

    [JsonPropertyName("squareArts")]
    public List<AssetDto>? SquareArts { get; set; }
}

internal sealed class ShowArtworkDto
{
    [JsonPropertyName("poster")]
    public AssetDto? Poster { get; set; }

    [JsonPropertyName("backdrop")]
    public AssetDto? Backdrop { get; set; }

    [JsonPropertyName("logo")]
    public AssetDto? Logo { get; set; }

    [JsonPropertyName("squareArt")]
    public AssetDto? SquareArt { get; set; }

    [JsonPropertyName("seasons")]
    public List<SeasonArtworkDto>? Seasons { get; set; }
}

internal sealed class SeasonArtworkDto
{
    [JsonPropertyName("seasonNumber")]
    public int? SeasonNumber { get; set; }

    [JsonPropertyName("poster")]
    public AssetDto? Poster { get; set; }

    [JsonPropertyName("episodes")]
    public List<EpisodeArtworkDto>? Episodes { get; set; }
}

internal sealed class EpisodeArtworkDto
{
    [JsonPropertyName("episodeNumber")]
    public int? EpisodeNumber { get; set; }

    [JsonPropertyName("titlecard")]
    public AssetDto? Titlecard { get; set; }
}
