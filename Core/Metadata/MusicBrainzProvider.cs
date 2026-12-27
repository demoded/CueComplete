using MetaBrainz.Common;
using MetaBrainz.MusicBrainz;
using MetaBrainz.MusicBrainz.Interfaces.Entities;
using MetaBrainz.MusicBrainz.Interfaces.Searches;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using CueComplete.Core.Metadata.Models;

namespace CueComplete.Core.Metadata;

public class MusicBrainzProvider : IMetadataProvider
{
    public string Name => "MusicBrainz";

    internal const string AppName = "CueComplete";
    internal const string DefaultContactUrl = "https://github.com/demoded/CueComplete";
    internal static readonly TimeSpan DefaultMinRequestInterval = TimeSpan.FromMilliseconds(1100);
    internal static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromSeconds(30);
    internal const int DefaultMaxRetries = 3;

    private static readonly RateLimiterState SharedRateLimiter = new();

    private readonly Query _mbClient;
    private readonly HttpClient _httpClient;
    private readonly Action<string>? _logCallback;
    private readonly RateLimiterState _rateLimiter;
    private readonly TimeSpan _minRequestInterval;
    private readonly int _maxRetries;
    private readonly TimeSpan _maxRetryDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<DateTimeOffset> _utcNow;

    internal sealed class RateLimiterState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset? LastCompletedUtc { get; set; }
    }

    public MusicBrainzProvider(HttpClient? httpClient = null, Action<string>? logCallback = null, string? contact = null)
        : this(httpClient, logCallback, contact, SharedRateLimiter, DefaultMinRequestInterval, DefaultMaxRetries, DefaultMaxRetryDelay, Task.Delay, () => DateTimeOffset.UtcNow)
    {
    }

    internal MusicBrainzProvider(
        HttpClient? httpClient,
        Action<string>? logCallback,
        string? contact,
        RateLimiterState rateLimiter,
        TimeSpan minRequestInterval,
        int maxRetries,
        TimeSpan maxRetryDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<DateTimeOffset> utcNow,
        Query? mbClient = null)
    {
        _logCallback = logCallback;
        _rateLimiter = rateLimiter;
        _minRequestInterval = minRequestInterval;
        _maxRetries = maxRetries;
        _maxRetryDelay = maxRetryDelay;
        _delayAsync = delayAsync;
        _utcNow = utcNow;

        string appVersion = GetAppVersion();
        string normalizedContact = NormalizeContact(contact);

        _mbClient = mbClient ?? new Query(AppName, appVersion, normalizedContact);

        if (httpClient != null)
        {
            _httpClient = httpClient;
        }
        else
        {
            _httpClient = new HttpClient();
        }

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppName, appVersion));
            _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue($"({normalizedContact})"));
        }
    }

    internal static string GetAppVersion()
    {
        var version = typeof(MusicBrainzProvider).Assembly.GetName().Version;
        if (version == null)
            return "1.0.0";

        return version.Build >= 0
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : $"{version.Major}.{version.Minor}";
    }

    internal static string NormalizeContact(string? contact)
    {
        if (string.IsNullOrWhiteSpace(contact))
            return DefaultContactUrl;

        string trimmed = contact.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.Contains('@') && !trimmed.Any(char.IsWhiteSpace))
            return $"mailto:{trimmed}";

        return trimmed;
    }

    private void Log(string message)
    {
        _logCallback?.Invoke(message);
    }

    internal async Task<T> ExecuteThrottledWithRetryAsync<T>(
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        Func<T, (bool ShouldRetry, TimeSpan? RetryAfter)>? shouldRetryResult = null,
        CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            bool willRetry = false;

            await _rateLimiter.Gate.WaitAsync(cancellationToken);
            try
            {
                if (_rateLimiter.LastCompletedUtc.HasValue)
                {
                    var elapsed = _utcNow() - _rateLimiter.LastCompletedUtc.Value;
                    var remaining = _minRequestInterval - elapsed;
                    if (remaining > TimeSpan.Zero)
                    {
                        await _delayAsync(remaining, cancellationToken);
                    }
                }

                try
                {
                    T result = await operation(cancellationToken);
                    if (shouldRetryResult != null)
                    {
                        var (retry, headerDelay) = shouldRetryResult(result);
                        if (retry && attempt < _maxRetries)
                        {
                            (result as IDisposable)?.Dispose();
                            retryAfter = headerDelay;
                            willRetry = true;
                        }
                        else
                        {
                            return result;
                        }
                    }
                    else
                    {
                        return result;
                    }
                }
                catch (Exception ex) when (attempt < _maxRetries && TryGetServiceUnavailableRetryAfter(ex, out var headerDelay))
                {
                    retryAfter = headerDelay;
                    willRetry = true;
                }
                finally
                {
                    _rateLimiter.LastCompletedUtc = _utcNow();
                }
            }
            finally
            {
                _rateLimiter.Gate.Release();
            }

            if (willRetry)
            {
                var backoff = ComputeRetryDelay(attempt + 1, retryAfter);
                Log($"MusicBrainz {operationName} returned HTTP 503; retrying in {backoff.TotalSeconds:0.#}s (attempt {attempt + 1}/{_maxRetries})...");
                await _delayAsync(backoff, cancellationToken);
            }
        }
    }

    internal TimeSpan ComputeRetryDelay(int retryNumber, TimeSpan? retryAfter)
    {
        TimeSpan delay = retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero
            ? retryAfter.Value
            : TimeSpan.FromSeconds(Math.Pow(2, retryNumber));

        if (delay < _minRequestInterval)
            delay = _minRequestInterval;
        if (delay > _maxRetryDelay)
            delay = _maxRetryDelay;

        return delay;
    }

    internal TimeSpan? ExtractRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header == null)
            return null;

        if (header.Delta.HasValue)
            return header.Delta.Value > TimeSpan.Zero ? header.Delta.Value : null;

        if (header.Date.HasValue)
        {
            var delta = header.Date.Value - _utcNow();
            return delta > TimeSpan.Zero ? delta : null;
        }

        return null;
    }

    private bool TryGetServiceUnavailableRetryAfter(Exception ex, out TimeSpan? retryAfter)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is HttpError httpError && httpError.Status == HttpStatusCode.ServiceUnavailable)
            {
                retryAfter = ExtractRetryAfter(httpError.ResponseHeaders?.RetryAfter);
                return true;
            }

            if (current is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                retryAfter = null;
                return true;
            }
        }

        retryAfter = null;
        return false;
    }

    public async Task<List<CueData>> SearchAsync(CueData sourceData)
    {
        return await SearchAsync(sourceData, null);
    }

    public async Task<List<CueData>> SearchAsync(CueData sourceData, Func<CueData, string, Task>? discogsEnricher)
    {
        var resultsList = new List<ISearchResult<IRelease>>();

        // 1. Prioritize direct identifier searches (Barcode, then Catalog Number) before DiscID/FreeDB lookups.
        if (!string.IsNullOrWhiteSpace(sourceData.Barcode) && DiscogsProvider.IsValidBarcodeCandidate(sourceData.Barcode))
        {
            var query = $"barcode:\"{sourceData.Barcode}\"";
            Log($"MusicBrainz query (Barcode): {query}");
            try
            {
                var searchResults = await ExecuteThrottledWithRetryAsync(
                    "Barcode search",
                    ct => _mbClient.FindReleasesAsync(query, 5, cancellationToken: ct));
                if (searchResults?.Results != null)
                    resultsList.AddRange(searchResults.Results);
            }
            catch (Exception ex)
            {
                Log($"MusicBrainz Barcode query error: {ex.Message}");
            }
        }

        if (resultsList.Count == 0 && !string.IsNullOrWhiteSpace(sourceData.CatalogNumber))
        {
            string escapedCatNo = Regex.Replace(sourceData.CatalogNumber, @"([+\-&&||!(){}\[\]^""~*?:\\/])", @"\$1");
            string catQuery = !string.IsNullOrWhiteSpace(sourceData.Artist)
                ? $"artist:\"{sourceData.Artist}\" AND catno:\"{escapedCatNo}\""
                : $"catno:\"{escapedCatNo}\"";

            Log($"MusicBrainz query (CatNo): {catQuery}");
            try
            {
                var searchResults = await ExecuteThrottledWithRetryAsync(
                    $"CatNo search ({sourceData.CatalogNumber})",
                    ct => _mbClient.FindReleasesAsync(catQuery, 5, cancellationToken: ct));
                if (searchResults?.Results != null && searchResults.Results.Count > 0)
                {
                    resultsList.AddRange(searchResults.Results);
                }
            }
            catch (Exception ex)
            {
                Log($"MusicBrainz CatNo query error: {ex.Message}");
            }
        }

        if (resultsList.Count > 0)
        {
            return await ProcessSearchResultsAsync(resultsList, sourceData, discogsEnricher);
        }

        // 2. If Barcode/CatNo found nothing, try MusicBrainz DiscID lookup (with fuzzy TOC fallback when available).
        // Note: MusicBrainz's /ws/2/release/ Lucene index does not support discid:/cdtoc: fields; /ws/2/discid/ is the authoritative endpoint.
        var list = new List<CueData>();
        int[]? toc = sourceData.MusicBrainzToc is { Length: > 3 } ? sourceData.MusicBrainzToc : null;
        bool hasDiscId = !string.IsNullOrWhiteSpace(sourceData.MusicBrainzDiscId);

        if (hasDiscId || toc != null)
        {
            string discIdParam = hasDiscId ? sourceData.MusicBrainzDiscId! : "-";
            string lookupLabel = hasDiscId
                ? (toc != null ? $"DiscID/TOC lookup ({discIdParam})" : $"DiscID lookup ({discIdParam})")
                : "TOC lookup";
            Log(hasDiscId
                ? $"Looking up MusicBrainz DiscID: {discIdParam}{(toc != null ? " (with TOC fallback)" : string.Empty)}"
                : "Looking up MusicBrainz TOC");

            try
            {
                var discResult = await ExecuteThrottledWithRetryAsync(
                    lookupLabel,
                    ct => _mbClient.LookupDiscIdAsync(discIdParam, toc: toc, inc: Include.ArtistCredits | Include.Labels, cancellationToken: ct));
                var discReleases = discResult?.Releases is { Count: > 0 }
                    ? discResult.Releases
                    : discResult?.Disc?.Releases;
                if (discReleases != null)
                {
                    foreach (var rel in discReleases.Take(10))
                    {
                        if (!string.IsNullOrWhiteSpace(sourceData.Artist) &&
                            rel.ArtistCredit != null && rel.ArtistCredit.Count > 0 &&
                            !rel.ArtistCredit.Any(ac => StringExtensions.MatchesArtist(ac.Name, sourceData.Artist)))
                        {
                            var skippedArtist = rel.ArtistCredit.FirstOrDefault()?.Name;
                            Log($"Skipping DiscID/TOC candidate '{rel.Title}' by '{skippedArtist}': artist did not match '{sourceData.Artist}'.");
                            continue;
                        }

                        var data = await LookupAndEnrichReleaseAsync(rel, sourceData, discogsEnricher, "Found Discogs link in MusicBrainz DiscID lookup");
                        Log($"MusicBrainz match (DiscID): ID={rel.Id}, Title={data.Album}, Date={data.ReleaseDate}, Barcode={data.Barcode}");
                        list.Add(data);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MusicBrainz DiscID lookup error: {ex.Message}");
            }

            if (list.Count > 0 && !string.IsNullOrWhiteSpace(sourceData.Artist))
            {
                var filteredList = list.Where(r => StringExtensions.MatchesArtist(r.Artist, sourceData.Artist)).ToList();
                if (filteredList.Count > 0)
                {
                    Log($"Filtered DiscID MusicBrainz results by artist '{sourceData.Artist}': count changed from {list.Count} to {filteredList.Count}");
                    list = filteredList;
                }
                else
                {
                    Log($"All DiscID MusicBrainz results filtered out by artist '{sourceData.Artist}'. Likely false positive matches.");
                    list.Clear();
                }
            }

            if (list.Count > 0)
            {
                return list.Count > 1
                    ? list.OrderByDescending(d => ReleaseScorer.CalculateScore(d, sourceData)).ToList()
                    : list;
            }
        }

        // 3. FreeDB ID lookup fallback.
        if (!string.IsNullOrWhiteSpace(sourceData.DiscId))
        {
            Log($"Looking up FreeDB ID: {sourceData.DiscId}");
            var freedbResult = await GetReleaseIdsFromFreeDbAsync(sourceData.DiscId);
            foreach (var releaseId in freedbResult.ReleaseIds.Take(10))
            {
                Log($"Found MusicBrainz Release ID via FreeDB: {releaseId}");
                try
                {
                    var releaseGuid = Guid.Parse(releaseId);
                    var release = await ExecuteThrottledWithRetryAsync(
                        $"release lookup ({releaseId})",
                        ct => _mbClient.LookupReleaseAsync(releaseGuid, Include.ArtistCredits | Include.DiscIds | Include.Labels | Include.Genres | Include.UrlRelationships | Include.Recordings, cancellationToken: ct));
                    var data = await MapAndEnrichReleaseAsync(release, sourceData, discogsEnricher, "Found Discogs link in MusicBrainz");
                    Log($"MusicBrainz match (FreeDB): ID={release.Id}, Title={release.Title}, Date={release.Date}, Barcode={release.Barcode}");
                    list.Add(data);
                }
                catch (Exception ex)
                {
                    Log($"Failed to lookup release by ID {releaseId}: {ex.Message}");
                }
            }

            if (list.Count > 0 && !string.IsNullOrWhiteSpace(sourceData.Artist))
            {
                var filteredList = list.Where(r => StringExtensions.MatchesArtist(r.Artist, sourceData.Artist)).ToList();
                if (filteredList.Count > 0)
                {
                    Log($"Filtered FreeDB MusicBrainz results by artist '{sourceData.Artist}': count changed from {list.Count} to {filteredList.Count}");
                    list = filteredList;
                }
                else
                {
                    Log($"All FreeDB MusicBrainz results filtered out by artist '{sourceData.Artist}'. Likely a FreeDB ID collision.");
                    list.Clear();
                }
            }

            if (list.Count > 0) return list;
        }

        // 4. Text search fallback by Artist + Album (and stripped album title).
        if (!string.IsNullOrWhiteSpace(sourceData.Artist) && !string.IsNullOrWhiteSpace(sourceData.Album))
        {
            string query = $"artist:\"{sourceData.Artist}\" AND release:\"{sourceData.Album}\"";
            Log($"MusicBrainz query: {query}");
            try
            {
                var searchResults = await ExecuteThrottledWithRetryAsync(
                    "release search",
                    ct => _mbClient.FindReleasesAsync(query, 5, cancellationToken: ct));
                if (searchResults?.Results != null)
                    resultsList.AddRange(searchResults.Results);
            }
            catch (Exception ex)
            {
                Log($"MusicBrainz query error: {ex.Message}");
            }

            if (resultsList.Count == 0)
            {
                var cleanAlbum = StringExtensions.StripTitleAnnotations(sourceData.Album);
                if (!string.IsNullOrWhiteSpace(cleanAlbum) && !string.Equals(cleanAlbum, sourceData.Album, StringComparison.OrdinalIgnoreCase))
                {
                    string fallbackQuery = $"artist:\"{sourceData.Artist}\" AND release:\"{cleanAlbum}\"";
                    Log($"MusicBrainz initial query returned 0 results. Retrying with stripped album title: {fallbackQuery}");
                    try
                    {
                        var fallbackResults = await ExecuteThrottledWithRetryAsync(
                            "stripped release search",
                            ct => _mbClient.FindReleasesAsync(fallbackQuery, 5, cancellationToken: ct));
                        if (fallbackResults?.Results != null)
                            resultsList.AddRange(fallbackResults.Results);
                    }
                    catch (Exception ex)
                    {
                        Log($"MusicBrainz stripped query error: {ex.Message}");
                    }
                }
            }
        }

        if (resultsList.Count == 0)
            return list;

        return await ProcessSearchResultsAsync(resultsList, sourceData, discogsEnricher);
    }

    private async Task<List<CueData>> ProcessSearchResultsAsync(
        List<ISearchResult<IRelease>> resultsList,
        CueData sourceData,
        Func<CueData, string, Task>? discogsEnricher)
    {
        var list = new List<CueData>();

        if (resultsList.Count > 1 && !string.IsNullOrWhiteSpace(sourceData.Artist))
        {
            var filtered = resultsList.Where(r =>
                r.Item.ArtistCredit != null &&
                r.Item.ArtistCredit.Any(ac => StringExtensions.MatchesArtist(ac.Name, sourceData.Artist))
            ).ToList();

            if (filtered.Count > 0)
            {
                Log($"Filtered MusicBrainz results by artist '{sourceData.Artist}': count changed from {resultsList.Count} to {filtered.Count}");
                resultsList = filtered;
            }
        }

        foreach (var result in resultsList)
        {
            var data = await LookupAndEnrichReleaseAsync(result.Item, sourceData, discogsEnricher, "Found Discogs link in MusicBrainz");
            Log($"MusicBrainz match: ID={result.Item.Id}, Title={data.Album}, Date={data.ReleaseDate}, Barcode={data.Barcode}");
            list.Add(data);
        }

        if (list.Count > 1)
        {
            list = list.OrderByDescending(d => ReleaseScorer.CalculateScore(d, sourceData)).ToList();
        }

        return list;
    }

    private async Task<CueData> LookupAndEnrichReleaseAsync(
        IRelease initialRelease,
        CueData sourceData,
        Func<CueData, string, Task>? discogsEnricher,
        string discogsLogPrefix)
    {
        var release = initialRelease;
        try
        {
            release = await ExecuteThrottledWithRetryAsync(
                $"release lookup ({release.Id})",
                ct => _mbClient.LookupReleaseAsync(release.Id, Include.ArtistCredits | Include.DiscIds | Include.Labels | Include.Genres | Include.UrlRelationships | Include.Recordings, cancellationToken: ct));
        }
        catch { /* Ignore lookup failure */ }

        return await MapAndEnrichReleaseAsync(release, sourceData, discogsEnricher, discogsLogPrefix);
    }

    private async Task<CueData> MapAndEnrichReleaseAsync(
        IRelease release,
        CueData sourceData,
        Func<CueData, string, Task>? discogsEnricher,
        string discogsLogPrefix)
    {
        var dto = MapToDto(release, sourceData.Artist, sourceData);
        var data = dto.ToCueData();

        string? discogsReleaseId = ExtractDiscogsReleaseId(release);
        if (!string.IsNullOrWhiteSpace(discogsReleaseId))
        {
            data.DiscogsId = discogsReleaseId;
            Log($"{discogsLogPrefix}: {discogsReleaseId}");
            if (discogsEnricher != null)
            {
                await discogsEnricher(data, discogsReleaseId);
            }
        }
        else if (!string.IsNullOrWhiteSpace(data.CatalogNumber) && discogsEnricher != null)
        {
            Log($"No Discogs link, trying to enrich via CatNo: {data.CatalogNumber}");
            await discogsEnricher(data, $"catno:{data.CatalogNumber}");
        }

        return data;
    }

    public async Task<FreeDbLookupResult> GetReleaseIdsFromFreeDbAsync(string freeDbId)
    {
        var result = new FreeDbLookupResult { DiscId = freeDbId };
        try
        {
            var url = $"https://musicbrainz.org/otherlookup/freedbid?other-lookup.freedbid={freeDbId}";
            using var response = await ExecuteThrottledWithRetryAsync(
                $"FreeDB lookup ({freeDbId})",
                async ct =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    return await _httpClient.SendAsync(request, ct);
                },
                res => res.StatusCode == HttpStatusCode.ServiceUnavailable
                    ? (true, ExtractRetryAfter(res.Headers.RetryAfter))
                    : (false, null));
            if (!response.IsSuccessStatusCode) return result;

            var html = await response.Content.ReadAsStringAsync();
            Log($"FreeDB API raw response for {url}: {html}");
            var matches = Regex.Matches(html, @"href=""/release/([a-f0-9\-]{36})""");
            foreach (Match match in matches)
            {
                result.ReleaseIds.Add(match.Groups[1].Value);
            }
            result.ReleaseIds = result.ReleaseIds.Distinct().ToList();
        }
        catch (Exception ex)
        {
            Log($"FreeDB lookup error: {ex.Message}");
        }
        return result;
    }

    private static MusicBrainzReleaseDto MapToDto(IRelease release, string? fallbackArtist, CueData? sourceData = null)
    {
        var dto = new MusicBrainzReleaseDto
        {
            ReleaseId = release.Id.ToString(),
            Artist = release.ArtistCredit?.FirstOrDefault()?.Name ?? fallbackArtist,
            Album = release.Title,
            Barcode = release.Barcode,
            Date = CueData.SanitizeYear(release.Date?.ToString()),
            ReleaseDate = release.Date?.ToString(),
            Country = release.Country,
            Discs = release.Media?.Count,
            Tracks = release.Media?.Sum(m => m.TrackCount)
        };

        if (release.Media != null && release.Media.Count > 0)
        {
            if (release.Media.Count == 1)
            {
                dto.DiscNumber = 1;
            }
            else if (sourceData != null && sourceData.Tracks.HasValue && sourceData.Tracks.Value > 0)
            {
                var matchedMedia = release.Media.Where(m => m.TrackCount == sourceData.Tracks.Value).ToList();
                if (matchedMedia.Count == 1)
                {
                    dto.DiscNumber = matchedMedia[0].Position;
                }
            }
        }

        if (release.LabelInfo != null && release.LabelInfo.Count > 0)
        {
            var labelInfo = release.LabelInfo[0];
            dto.Label = labelInfo.Label?.Name;
            dto.CatalogNumber = labelInfo.CatalogNumber;
        }

        if (release.Genres != null && release.Genres.Count > 0)
        {
            dto.Genre = release.Genres[0].Name;
        }

        return dto;
    }

    private static string? ExtractDiscogsReleaseId(IRelease release)
    {
        if (release.Relationships == null) return null;
        foreach (var rel in release.Relationships)
        {
            if (rel.Type == "discogs" && rel.TargetType == EntityType.Url && rel.Url?.Resource != null)
            {
                var match = Regex.Match(rel.Url.Resource.ToString(), @"discogs\.com/release/(\d+)");
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }
            }
        }
        return null;
    }
}
