using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Mediux.Dtos;
using Jellyfin.Plugin.Mediux.Selection;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediux.Client;

/// <summary>
/// Client for the MediUX public API and image CDN.
/// </summary>
public class MediuxApiClient
{
    /// <summary>Longest server-requested wait that is honoured inline before failing the request.</summary>
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);

    /// <summary>Limits simultaneous API requests, since each show set needs its own request.</summary>
    private readonly SemaphoreSlim _requestLimiter = new(4);

    /// <summary>Lets concurrent collection lookups share one download of the collection index.</summary>
    private readonly SemaphoreSlim _collectionIndexLock = new(1);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServerConfigurationManager _config;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<MediuxApiClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediuxApiClient"/> class.
    /// </summary>
    public MediuxApiClient(
        IHttpClientFactory httpClientFactory,
        IServerConfigurationManager config,
        IFileSystem fileSystem,
        ILogger<MediuxApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a TMDB id from a TVDB id for shows.
    /// </summary>
    public async Task<string?> ResolveShowTmdbIdFromTvdbAsync(string tvdbId, CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath("tvdb-show", tvdbId + ".json");
        if (TryReadCache(cachePath, out var cached) && !string.IsNullOrEmpty(cached))
        {
            _logger.LogDebug("MediUX: TVDB show {TvdbId} -> TMDB {TmdbId} (cached)", tvdbId, cached);
            return cached;
        }

        var title = await LookupTitleAsync("shows", "tvdb", tvdbId, cancellationToken).ConfigureAwait(false);
        var id = title?.ExternalIds?.Tmdb;
        _logger.LogDebug("MediUX: TVDB show {TvdbId} -> TMDB {TmdbId} (API)", tvdbId, id ?? "(not found)");
        await WriteCacheAsync(cachePath, id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    /// Resolves a TMDB id from a TVDB id for movies.
    /// </summary>
    public async Task<string?> ResolveMovieTmdbIdFromTvdbAsync(string tvdbId, CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath("tvdb-movie", tvdbId + ".json");
        if (TryReadCache(cachePath, out var cached) && !string.IsNullOrEmpty(cached))
        {
            _logger.LogDebug("MediUX: TVDB movie {TvdbId} -> TMDB {TmdbId} (cached)", tvdbId, cached);
            return cached;
        }

        var title = await LookupTitleAsync("movies", "tvdb", tvdbId, cancellationToken).ConfigureAwait(false);
        var id = title?.ExternalIds?.Tmdb;
        _logger.LogDebug("MediUX: TVDB movie {TvdbId} -> TMDB {TmdbId} (API)", tvdbId, id ?? "(not found)");
        await WriteCacheAsync(cachePath, id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    /// Gets movie sets for a TMDB id.
    /// </summary>
    public Task<IReadOnlyList<MediuxSet>> GetMovieSetsAsync(string tmdbId, CancellationToken cancellationToken)
        => GetMovieSetsAsync(tmdbId, forceRefresh: false, cancellationToken);

    /// <summary>
    /// Gets movie sets for a TMDB id, optionally bypassing the disk cache.
    /// </summary>
    public async Task<IReadOnlyList<MediuxSet>> GetMovieSetsAsync(
        string tmdbId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var result = await GetMovieSetsWithPriorAsync(tmdbId, forceRefresh, cancellationToken).ConfigureAwait(false);
        return result.Sets;
    }

    /// <summary>
    /// Gets movie sets and the prior cache snapshot (when force-refreshing).
    /// </summary>
    public async Task<(IReadOnlyList<MediuxSet> Sets, IReadOnlyList<MediuxSet>? Prior)> GetMovieSetsWithPriorAsync(
        string tmdbId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath("movies", tmdbId + ".json");
        IReadOnlyList<MediuxSet>? prior = null;
        if (TryReadCacheBytes(cachePath, out var priorBytes))
        {
            prior = DeserializeSets(priorBytes);
        }

        if (!forceRefresh && TryGetFreshCacheBytes(cachePath, out var bytes))
        {
            var cached = DeserializeSets(bytes);
            _logger.LogDebug("MediUX: Movie {TmdbId} has {Count} cached sets", tmdbId, cached?.Count ?? 0);
            return (cached ?? [], prior);
        }

        try
        {
            _logger.LogDebug("MediUX: Fetching movie sets for TMDB {TmdbId} (forceRefresh={Force})", tmdbId, forceRefresh);
            var sets = await FetchMovieSetsAsync(tmdbId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("MediUX: Movie {TmdbId} found {Count} sets with {ImageCount} total images",
                tmdbId, sets.Count, sets.Sum(s => s.Images.Count));

            await WriteJsonCacheAsync(cachePath, sets, cancellationToken).ConfigureAwait(false);
            return (sets, prior);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("MediUX: Movie {TmdbId} not found on MediUX (404)", tmdbId);
            await WriteJsonCacheAsync(cachePath, Array.Empty<MediuxSet>(), cancellationToken).ConfigureAwait(false);
            return ([], prior);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MediUX: Error fetching movie sets for TMDB {TmdbId}", tmdbId);
            return (prior ?? [], prior);
        }
    }

    /// <summary>
    /// Gets show sets for a TMDB id.
    /// </summary>
    public Task<IReadOnlyList<MediuxSet>> GetShowSetsAsync(string tmdbId, CancellationToken cancellationToken)
        => GetShowSetsAsync(tmdbId, forceRefresh: false, cancellationToken);

    /// <summary>
    /// Gets show sets for a TMDB id, optionally bypassing the disk cache.
    /// </summary>
    public async Task<IReadOnlyList<MediuxSet>> GetShowSetsAsync(
        string tmdbId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var result = await GetShowSetsWithPriorAsync(tmdbId, forceRefresh, cancellationToken).ConfigureAwait(false);
        return result.Sets;
    }

    /// <summary>
    /// Gets show sets and the prior cache snapshot (when force-refreshing).
    /// </summary>
    public async Task<(IReadOnlyList<MediuxSet> Sets, IReadOnlyList<MediuxSet>? Prior)> GetShowSetsWithPriorAsync(
        string tmdbId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath("shows", tmdbId + ".json");
        IReadOnlyList<MediuxSet>? prior = null;
        if (TryReadCacheBytes(cachePath, out var priorBytes))
        {
            prior = DeserializeSets(priorBytes);
        }

        if (!forceRefresh && TryGetFreshCacheBytes(cachePath, out var bytes))
        {
            var cached = DeserializeSets(bytes);
            _logger.LogDebug("MediUX: Show {TmdbId} has {Count} cached sets", tmdbId, cached?.Count ?? 0);
            return (cached ?? [], prior);
        }

        try
        {
            _logger.LogDebug("MediUX: Fetching show sets for TMDB {TmdbId} (forceRefresh={Force})", tmdbId, forceRefresh);
            var sets = await FetchShowSetsAsync(tmdbId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("MediUX: Show {TmdbId} found {Count} sets with {ImageCount} total images",
                tmdbId, sets.Count, sets.Sum(s => s.Images.Count));

            await WriteJsonCacheAsync(cachePath, sets, cancellationToken).ConfigureAwait(false);
            return (sets, prior);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("MediUX: Show {TmdbId} not found on MediUX (404)", tmdbId);
            await WriteJsonCacheAsync(cachePath, Array.Empty<MediuxSet>(), cancellationToken).ConfigureAwait(false);
            return ([], prior);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MediUX: Error fetching show sets for TMDB {TmdbId}", tmdbId);
            return (prior ?? [], prior);
        }
    }

    /// <summary>
    /// Gets a collection's own sets and the prior cache snapshot, by TMDB collection id or else by name.
    /// </summary>
    public async Task<(IReadOnlyList<MediuxSet> Sets, IReadOnlyList<MediuxSet>? Prior)> GetCollectionSetsWithPriorAsync(
        string? name,
        string? tmdbId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(tmdbId + "|" + CollectionMatcher.Normalize(name)));
        var cachePath = GetCachePath("collections", Convert.ToHexString(key) + ".json");
        var prior = TryReadCacheBytes(cachePath, out var priorBytes) ? DeserializeSets(priorBytes) : null;
        if (!forceRefresh && TryGetFreshCacheBytes(cachePath, out var bytes))
        {
            return (DeserializeSets(bytes) ?? [], prior);
        }

        try
        {
            var sets = await FetchCollectionArtworkAsync(name, tmdbId, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("MediUX: Collection {Name} found {Count} sets with {ImageCount} total images",
                name, sets.Count, sets.Sum(s => s.Images.Count));

            await WriteJsonCacheAsync(cachePath, sets, cancellationToken).ConfigureAwait(false);
            return (sets, prior);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MediUX: Error fetching sets for collection {Name}", name);
            return (prior ?? [], prior);
        }
    }

    /// <summary>
    /// Builds an asset download URL for the configured quality.
    /// </summary>
    public string BuildAssetUrl(MediuxImage image)
    {
        // Logos always use the original, since they have no JPEG rendition.
        var quality = Plugin.Instance?.Configuration.DownloadQuality ?? "optimized";
        var useOriginal = image.Slot.Kind == ImageSlotKind.Logo
            || !string.Equals(quality, "optimized", StringComparison.OrdinalIgnoreCase);

        // Set lists cached by older plugin versions have no extension.
        return useOriginal && !string.IsNullOrEmpty(image.Extension)
            ? $"{Plugin.ImageBaseUrl}/assets/original/{image.AssetId}.{image.Extension}"
            : BuildPreviewSourceUrl(image.AssetId);
    }

    /// <summary>
    /// Builds a CDN URL for preview generation (always requests JPEG for Skia compatibility).
    /// </summary>
    public string BuildPreviewSourceUrl(string assetId)
        => $"{Plugin.ImageBaseUrl}/assets/jpg/{Uri.EscapeDataString(assetId)}.jpg";

    /// <summary>
    /// Builds a relative Jellyfin API URL for a cached preview thumbnail.
    /// </summary>
    public string BuildPreviewUrl(MediuxImage image, int maxWidth)
    {
        if (image.Slot.Kind == ImageSlotKind.Logo)
        {
            // Logos have no JPEG rendition to build a preview from, so use the CDN thumbnail.
            return $"{Plugin.ImageBaseUrl}/assets/w300/{image.AssetId}.avif";
        }

        var version = FormatAssetVersion(image.ModifiedOn);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"/MediUX/Preview?assetId={Uri.EscapeDataString(image.AssetId)}&v={Uri.EscapeDataString(version)}&w={maxWidth}");
    }

    /// <summary>
    /// Formats a MediUX asset modified timestamp for cache-busting query parameters.
    /// </summary>
    public static string FormatAssetVersion(string? modifiedOn)
    {
        if (DateTimeOffset.TryParse(modifiedOn, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        }

        return DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Downloads an image from MediUX.
    /// </summary>
    public Task<HttpResponseMessage> GetImageResponseAsync(string url, CancellationToken cancellationToken)
    {
        _logger.LogDebug("MediUX: Downloading image from {Url}", url);
        var client = _httpClientFactory.CreateClient(Plugin.HttpClientName);
        return client.GetAsync(new Uri(url), cancellationToken);
    }

    private async Task<T?> GetApiAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        await _requestLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = _httpClientFactory.CreateClient(Plugin.HttpClientName);
            var requestUri = new Uri(Plugin.ApiBaseUrl + path);
            _logger.LogDebug("MediUX: GET {Uri}", requestUri);

            var response = await client.GetAsync(requestUri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                && GetRetryWait(response) is { } wait
                && wait <= MaxRetryWait)
            {
                _logger.LogWarning("MediUX: API asked to slow down, retrying in {Seconds}s", wait.TotalSeconds);
                response.Dispose();
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                response = await client.GetAsync(requestUri, cancellationToken).ConfigureAwait(false);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogDebug(
                        "MediUX: {Uri} returned HTTP {StatusCode}: {Body}",
                        requestUri,
                        (int)response.StatusCode,
                        body.Length > 500 ? body[..500] : body);
                    response.EnsureSuccessStatusCode();
                }

                return JsonSerializer.Deserialize<ApiResponse<T>>(body, JsonDefaults.Options)?.Data;
            }
        }
        finally
        {
            _requestLimiter.Release();
        }
    }

    private static TimeSpan? GetRetryWait(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        var wait = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    /// <summary>
    /// Finds a title by external id. The API redirects to the title, or returns 404 when it has none.
    /// </summary>
    private async Task<TitleDto?> LookupTitleAsync(string family, string provider, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await GetApiAsync<TitleDto>($"/{family}/{provider}/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<MediuxSet>> FetchMovieSetsAsync(string tmdbId, CancellationToken cancellationToken)
    {
        var title = await LookupTitleAsync("movies", "tmdb", tmdbId, cancellationToken).ConfigureAwait(false);
        if (title is null)
        {
            return [];
        }

        var movieSets = await GetApiAsync<List<SetDto>>($"/movies/{title.Id}/sets", cancellationToken).ConfigureAwait(false) ?? [];
        var collectionSets = await FetchCollectionSetsAsync(title.Collection?.Id, cancellationToken).ConfigureAwait(false);
        var sets = movieSets.Concat(collectionSets).DistinctBy(static s => s.Id).ToList();
        if (sets.Count == 0)
        {
            return [];
        }

        var assets = await GetApiAsync<TitleAssetsDto>($"/movies/{title.Id}/assets", cancellationToken).ConfigureAwait(false);
        return MapTitleSets(sets, assets);
    }

    private async Task<List<SetDto>> FetchCollectionSetsAsync(long? collectionId, CancellationToken cancellationToken)
    {
        if (collectionId is null)
        {
            return [];
        }

        try
        {
            return await GetApiAsync<List<SetDto>>($"/collections/{collectionId}/sets", cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return [];
        }
    }

    private async Task<List<MediuxSet>> FetchCollectionArtworkAsync(string? name, string? tmdbId, CancellationToken cancellationToken)
    {
        var title = string.IsNullOrWhiteSpace(tmdbId)
            ? null
            : await LookupTitleAsync("collections", "tmdb", tmdbId, cancellationToken).ConfigureAwait(false);

        IEnumerable<long> collectionIds;
        if (title is not null)
        {
            collectionIds = [title.Id];
        }
        else
        {
            var index = await GetCollectionIndexAsync(cancellationToken).ConfigureAwait(false);
            var matches = CollectionMatcher.Match(name, index.Where(static c => c.HasSets), static c => c.Title);
            _logger.LogDebug("MediUX: Collection {Name} matched: {Titles}", name, string.Join(", ", matches.Select(static m => m.Title)));
            collectionIds = matches.Select(static m => m.Id);
        }

        var result = new List<MediuxSet>();
        foreach (var id in collectionIds)
        {
            var sets = await FetchCollectionSetsAsync(id, cancellationToken).ConfigureAwait(false);
            if (sets.Count > 0)
            {
                var assets = await GetApiAsync<TitleAssetsDto>($"/collections/{id}/assets", cancellationToken).ConfigureAwait(false);
                result.AddRange(MapTitleSets(sets, assets));
            }
        }

        return result.DistinctBy(static s => s.Id).ToList();
    }

    private async Task<List<CollectionIndexDto>> GetCollectionIndexAsync(CancellationToken cancellationToken)
    {
        await _collectionIndexLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The index takes dozens of requests, so it is kept for a day even when set list caching is off.
            var cachePath = GetCachePath("collections", "index.json");
            if (TryGetFreshCacheBytes(cachePath, out var bytes, minDays: 1)
                && JsonSerializer.Deserialize<List<CollectionIndexDto>>(bytes, JsonDefaults.Options) is { } cached)
            {
                return cached;
            }

            var chunks = await GetApiAsync<List<IndexChunkDto>>("/collections", cancellationToken).ConfigureAwait(false) ?? [];
            var parts = await Task.WhenAll(chunks
                .Where(static c => c.Path?.StartsWith('/') == true)
                .Select(c => GetApiAsync<List<CollectionIndexDto>>(c.Path!, cancellationToken))).ConfigureAwait(false);
            var index = parts.SelectMany(static p => p ?? []).ToList();
            await WriteJsonCacheAsync(cachePath, index, cancellationToken).ConfigureAwait(false);
            return index;
        }
        finally
        {
            _collectionIndexLock.Release();
        }
    }

    private async Task<List<MediuxSet>> FetchShowSetsAsync(string tmdbId, CancellationToken cancellationToken)
    {
        var title = await LookupTitleAsync("shows", "tmdb", tmdbId, cancellationToken).ConfigureAwait(false);
        if (title is null)
        {
            return [];
        }

        // Season posters and title cards are only available from each set's own details.
        var sets = await GetApiAsync<List<SetDto>>($"/shows/{title.Id}/sets", cancellationToken).ConfigureAwait(false) ?? [];
        var details = await Task.WhenAll(sets.Select(s => FetchShowSetAsync(s.Id, cancellationToken))).ConfigureAwait(false);
        return MapShowSets(details);
    }

    private async Task<SetDto?> FetchShowSetAsync(long setId, CancellationToken cancellationToken)
    {
        try
        {
            return await GetApiAsync<SetDto>($"/show-set/{setId}", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Removed since the set list was built.
            return null;
        }
    }

    private static List<MediuxSet> MapTitleSets(List<SetDto> dtos, TitleAssetsDto? assets)
    {
        var result = new List<MediuxSet>(dtos.Count);
        foreach (var dto in dtos)
        {
            // A title's asset list only holds its own artwork, so the rest of a collection set is left out.
            AssetDto? Find(List<AssetDto>? list)
                => list?.FirstOrDefault(a => a.Set?.Id == dto.Id);

            var images = new List<MediuxImage>();
            AddAsset(images, Find(assets?.Posters), new ImageSlot(ImageSlotKind.Primary));
            AddAsset(images, Find(assets?.Backdrops), new ImageSlot(ImageSlotKind.Backdrop));
            AddAsset(images, Find(assets?.Logos), new ImageSlot(ImageSlotKind.Logo));
            AddAsset(images, Find(assets?.SquareArts), new ImageSlot(ImageSlotKind.AlbumArt));
            AddSet(result, dto, images);
        }

        return result;
    }

    private static List<MediuxSet> MapShowSets(IEnumerable<SetDto?> dtos)
    {
        var result = new List<MediuxSet>();
        foreach (var dto in dtos)
        {
            if (dto?.Show is not { } show)
            {
                continue;
            }

            var images = new List<MediuxImage>();
            AddAsset(images, show.Poster, new ImageSlot(ImageSlotKind.Primary));
            AddAsset(images, show.Backdrop, new ImageSlot(ImageSlotKind.Backdrop));

            foreach (var season in show.Seasons ?? [])
            {
                if (season.SeasonNumber is not int seasonNumber)
                {
                    continue;
                }

                AddAsset(images, season.Poster, new ImageSlot(ImageSlotKind.SeasonPrimary, seasonNumber));
                foreach (var episode in season.Episodes ?? [])
                {
                    if (episode.EpisodeNumber is int episodeNumber)
                    {
                        AddAsset(images, episode.Titlecard, new ImageSlot(ImageSlotKind.EpisodeTitleCard, seasonNumber, episodeNumber));
                    }
                }
            }

            AddAsset(images, show.Logo, new ImageSlot(ImageSlotKind.Logo));
            AddAsset(images, show.SquareArt, new ImageSlot(ImageSlotKind.AlbumArt));
            AddSet(result, dto, images);
        }

        return result;
    }

    private static void AddSet(List<MediuxSet> sets, SetDto dto, List<MediuxImage> images)
    {
        if (images.Count == 0)
        {
            return;
        }

        sets.Add(new MediuxSet
        {
            Id = dto.Id.ToString(CultureInfo.InvariantCulture),
            SetTitle = dto.Title ?? string.Empty,
            Username = dto.Creator?.Username ?? string.Empty,
            Popularity = dto.DownloadAverage ?? 0,
            DateUpdated = ParseDate(dto.UpdatedAt),
            Images = images
        });
    }

    private static void AddAsset(List<MediuxImage> images, AssetDto? asset, ImageSlot slot)
    {
        if (string.IsNullOrEmpty(asset?.Id))
        {
            return;
        }

        images.Add(new MediuxImage
        {
            AssetId = asset.Id,
            Slot = slot,
            ModifiedOn = asset.UpdatedAt,
            Extension = asset.Extension,
            Language = asset.Language
        });
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : null;
    }

    private static string FormatVersion(string? modifiedOn) => FormatAssetVersion(modifiedOn);

    private string GetCachePath(string folder, string fileName)
    {
        var dir = Path.Combine(_config.ApplicationPaths.CachePath, "mediux", folder);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private bool TryGetFreshCacheBytes(string path, out byte[] bytes, int minDays = 0)
    {
        bytes = [];
        if (!TryReadCacheBytes(path, out bytes))
        {
            return false;
        }

        var info = _fileSystem.GetFileSystemInfo(path);
        var maxDays = Math.Max(minDays, GetSetListCacheDays());
        if (maxDays <= 0)
        {
            return false;
        }

        if ((DateTime.UtcNow - _fileSystem.GetLastWriteTimeUtc(info)).TotalDays > maxDays)
        {
            _logger.LogDebug("MediUX: Cache expired for {Path}", path);
            return false;
        }

        return true;
    }

    private bool TryReadCacheBytes(string path, out byte[] bytes)
    {
        bytes = [];
        var info = _fileSystem.GetFileSystemInfo(path);
        if (!info.Exists)
        {
            return false;
        }

        bytes = File.ReadAllBytes(path);
        return true;
    }

    private bool TryReadCache(string path, out string value)
    {
        value = string.Empty;
        if (!TryReadCacheBytes(path, out var bytes))
        {
            return false;
        }

        var info = _fileSystem.GetFileSystemInfo(path);
        var maxDays = GetSetListCacheDays();
        if (maxDays > 0 && (DateTime.UtcNow - _fileSystem.GetLastWriteTimeUtc(info)).TotalDays > maxDays)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(bytes).Trim().Trim('"');
        return true;
    }

    private static int GetSetListCacheDays()
    {
        var days = Plugin.Instance?.Configuration.SetListCacheDays ?? 7;
        if (days < 0)
        {
            return 0;
        }

        return days > 30 ? 30 : days;
    }

    private static async Task WriteCacheAsync(string path, string value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, value, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonCacheAsync(string path, object value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
    }

    private static List<MediuxSet>? DeserializeSets(byte[] bytes)
        => JsonSerializer.Deserialize<List<MediuxSet>>(bytes, JsonDefaults.Options);
}
