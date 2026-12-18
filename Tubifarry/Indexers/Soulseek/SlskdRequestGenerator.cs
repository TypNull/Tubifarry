using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Exceptions;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tubifarry.Core.Replacements;
using Tubifarry.Core.Telemetry;
using Tubifarry.Core.Utilities;
using Tubifarry.Indexers.Soulseek.Search.Core;

namespace Tubifarry.Indexers.Soulseek
{
    internal class SlskdRequestGenerator : IIndexerRequestGenerator<LazyIndexerPageableRequest>
    {
        private static readonly TimeSpan SearchStartupGrace = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan SearchDrainGrace = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan SearchQueueGrace = TimeSpan.FromMinutes(2);
        private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly SlskdIndexer _indexer;
        private readonly Logger _logger;
        private readonly IHttpClient _client;
        private readonly ISlskdSearchChain _searchPipeline;
        private readonly ISentryHelper _sentry;
        private readonly HashSet<string> _processedSearches = new(StringComparer.OrdinalIgnoreCase);

        private static SemaphoreSlim? _searchLimiter;
        private static readonly Lock _limiterLock = new();
        private static int _currentLimit;

        private SlskdSettings Settings => _indexer.Settings;

        public SlskdRequestGenerator(SlskdIndexer indexer, ISlskdSearchChain searchPipeline, IHttpClient client, ISentryHelper sentry)
        {
            _indexer = indexer;
            _client = client;
            _searchPipeline = searchPipeline;
            _sentry = sentry;
            _logger = NzbDroneLogger.GetLogger(this);
        }

        public IndexerPageableRequestChain<LazyIndexerPageableRequest> GetRecentRequests() => new LazyIndexerPageableRequestChain(Settings.MinimumResults);

        public IndexerPageableRequestChain<LazyIndexerPageableRequest> GetSearchRequests(AlbumSearchCriteria searchCriteria)
        {
            _logger.Trace($"Setting up lazy search for album: {searchCriteria.AlbumQuery} by artist: {searchCriteria.ArtistQuery}");

            Album? album = searchCriteria.Albums.FirstOrDefault();
            List<AlbumRelease>? albumReleases = album?.AlbumReleases?.Value;
            AlbumRelease? monitoredRelease = albumReleases?.FirstOrDefault(r => r.Monitored);
            int trackCount = monitoredRelease?.TrackCount
                ?? (albumReleases?.Any() == true ? albumReleases.Min(x => x.TrackCount) : 0);
            AlbumRelease? trackSource = monitoredRelease ?? albumReleases?.FirstOrDefault(x => x.Tracks?.Value is { Count: > 0 });
            List<Track>? trackList = trackSource?.Tracks?.Value?.Where(x => !string.IsNullOrEmpty(x.Title)).ToList();
            List<string> tracks = trackList?.Select(x => x.Title).ToList() ?? [];
            List<int> trackDurations = trackList?.Where(t => t.Duration > 0).Select(t => t.Duration).ToList() ?? [];
            List<int> trackCounts = albumReleases?.Select(r => r.TrackCount).Where(c => c > 0).Distinct().Order().ToList() ?? [];
            if (trackCounts.Count == 0 && trackCount > 0)
                trackCounts = [trackCount];

            _processedSearches.Clear();

            SearchContext context = new(
                Artist: searchCriteria.ArtistQuery,
                Album: searchCriteria.ArtistQuery != searchCriteria.AlbumQuery ? searchCriteria.AlbumQuery : null,
                Year: searchCriteria.AlbumYear.ToString(),
                PrimaryType: GetPrimaryAlbumType(album?.AlbumType),
                Interactive: searchCriteria.InteractiveSearch,
                TrackCount: trackCount,
                Aliases: searchCriteria.Artist?.Metadata.Value.Aliases ?? [],
                Tracks: tracks,
                TrackDurations: trackDurations,
                Settings: Settings,
                ProcessedSearches: _processedSearches,
                SearchCriteria: searchCriteria)
            {
                TrackCounts = trackCounts
            };

            return _searchPipeline.BuildChain(context, ExecuteSearch);
        }

        public IndexerPageableRequestChain<LazyIndexerPageableRequest> GetSearchRequests(ArtistSearchCriteria searchCriteria)
        {
            _logger.Debug($"Setting up lazy search for artist: {searchCriteria.CleanArtistQuery}");

            Album? album = searchCriteria.Albums.FirstOrDefault();
            List<AlbumRelease>? albumReleases = album?.AlbumReleases?.Value;
            AlbumRelease? monitoredRelease = albumReleases?.FirstOrDefault(r => r.Monitored);
            int trackCount = monitoredRelease?.TrackCount
                ?? (albumReleases?.Any() == true ? albumReleases.Min(x => x.TrackCount) : 0);
            AlbumRelease? trackSource = monitoredRelease ?? albumReleases?.FirstOrDefault(x => x.Tracks?.Value is { Count: > 0 });
            List<Track>? trackList = trackSource?.Tracks?.Value?.Where(x => !string.IsNullOrEmpty(x.Title)).ToList();
            List<string> tracks = trackList?.Select(x => x.Title).ToList() ?? [];
            List<int> trackDurations = trackList?.Where(t => t.Duration > 0).Select(t => t.Duration).ToList() ?? [];

            _processedSearches.Clear();

            SearchContext context = new(
                Artist: searchCriteria.CleanArtistQuery,
                Album: null,
                Year: null,
                PrimaryType: GetPrimaryAlbumType(album?.AlbumType),
                Interactive: searchCriteria.InteractiveSearch,
                TrackCount: trackCount,
                Aliases: searchCriteria.Artist?.Metadata.Value.Aliases ?? [],
                Tracks: tracks,
                TrackDurations: trackDurations,
                Settings: Settings,
                ProcessedSearches: _processedSearches,
                SearchCriteria: searchCriteria);

            return _searchPipeline.BuildChain(context, ExecuteSearch);
        }

        private IEnumerable<IndexerRequest> ExecuteSearch(SearchQuery query)
        {
            string? searchText = query.SearchText;
            if (string.IsNullOrWhiteSpace(searchText))
            {
                searchText = SlskdTextProcessor.RewriteRestrictedTerms(
                    SlskdTextProcessor.BuildSearchText(query.Artist, query.Album));
            }

            if (string.IsNullOrWhiteSpace(searchText))
                return [];

            ISpan? span = _sentry.StartSpan("slskd.search");
            _sentry.SetSpanData(span, "search.query", searchText);
            _sentry.SetSpanData(span, "search.artist", query.Artist);
            _sentry.SetSpanData(span, "search.album", query.Album);

            try
            {
                IndexerRequest? request = GetRequestsAsync(query, searchText).GetAwaiter().GetResult();
                if (request != null)
                {
                    _logger.Trace($"Successfully generated request for search: {searchText}");
                    _sentry.FinishSpan(span, SpanStatus.Ok);
                    return [request];
                }
                else
                {
                    _logger.Trace($"GetRequestsAsync returned null for search: {searchText}");
                }
            }
            catch (RequestLimitReachedException)
            {
                _sentry.FinishSpan(span, SpanStatus.ResourceExhausted);
                throw;
            }
            catch (SlskdUnavailableException)
            {
                _sentry.FinishSpan(span, SpanStatus.Unavailable);
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Error executing search: {searchText}");
                _sentry.FinishSpan(span, ex);
            }

            return [];
        }


        private SemaphoreSlim GetSearchLimiter()
        {
            lock (_limiterLock)
            {
                if (_searchLimiter == null || _currentLimit != Settings.ConcurrentSearchLimit)
                {
                    _searchLimiter?.Dispose();
                    _currentLimit = Settings.ConcurrentSearchLimit;
                    _searchLimiter = new SemaphoreSlim(Settings.ConcurrentSearchLimit, Settings.ConcurrentSearchLimit);
                    _logger.Debug($"Search limiter initialized: {_currentLimit} concurrent");
                }
                return _searchLimiter;
            }
        }

        private async Task<IndexerRequest?> GetRequestsAsync(SearchQuery query, string searchText)
        {
            SlskdHealthState health = await SlskdHealth.GetAsync(_client, Settings.BaseUrl, Settings.ApiKey);
            if (!health.Ready)
                throw new SlskdUnavailableException(health.Message);

            SemaphoreSlim limiter = GetSearchLimiter();
            await limiter.WaitAsync();

            try
            {
                int retryCount = 0;
                int delaySeconds = 30;

                while (retryCount <= Settings.MaxRetryAttempts)
                {
                    try
                    {
                        if (retryCount > 0)
                        {
                            _logger.Info($"Retry {retryCount}/{Settings.MaxRetryAttempts} for '{searchText}' after {delaySeconds}s");
                            await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                            delaySeconds *= 2;
                        }

                        _logger.Debug($"Search: {searchText}");

                        SlskdSearchRequestBody searchData = CreateSearchData(searchText, GetFewestTracks(query), query.MinimumResponseFileCount);
                        string searchId = searchData.Id;
                        HttpRequest searchRequest = CreateSearchRequest(searchData);

                        await ExecuteSearchAsync(searchRequest, searchId);

                        _sentry.LogSearch(searchId, searchText, query.Artist, query.Album, "SlskdSearch", 0);
                        _sentry.LogSearchSettings(
                            searchId,
                            Settings.TrackCountFilter,
                            Settings.NormalizedSeach,
                            Settings.AppendYear,
                            Settings.HandleVolumeVariations,
                            Settings.UseFallbackSearch,
                            Settings.UseTrackFallback,
                            Settings.MinimumResults,
                            !string.IsNullOrEmpty(Settings.SearchTemplates));
                        _sentry.LogExpectedTracks(searchId, query.Tracks?.ToList() ?? [], query.TrackCount);

                        dynamic request = CreateResultRequest(searchId, query);
                        return new IndexerRequest(request);
                    }
                    catch (HttpException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
                    {
                        SlskdHealth.Invalidate(Settings.BaseUrl);
                        throw new SlskdUnavailableException($"Slskd at {Settings.BaseUrl} is not connected and logged in to the Soulseek server: {ex.Response.Content}");
                    }
                    catch (HttpException ex) when (ex.Response?.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        if (retryCount < Settings.MaxRetryAttempts)
                        {
                            _logger.Warn($"Slskd busy for '{searchText}' (attempt {retryCount + 1}/{Settings.MaxRetryAttempts + 1}). Manual search or multiple instances?");
                            retryCount++;
                            continue;
                        }

                        _logger.Error($"Slskd busy for '{searchText}' after {Settings.MaxRetryAttempts} retries. Check for manual searches or multiple instances.");
                        return null;
                    }
                    catch (HttpException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
                    {
                        _logger.Warn($"Search request failed for: {searchText}. Error: {ex.Message}");
                        return null;
                    }
                    catch (Exception ex) when (SlskdHealth.IsTransportFailure(ex))
                    {
                        SlskdHealth.Invalidate(Settings.BaseUrl);
                        throw new SlskdUnavailableException($"Slskd at {Settings.BaseUrl} is unreachable: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        SlskdHealth.Invalidate(Settings.BaseUrl);
                        _logger.Error(ex, $"Error generating search request for: {searchText}");
                        return null;
                    }
                }

                return null;
            }
            finally
            {
                limiter.Release();
            }
        }

        private static int GetFewestTracks(SearchQuery query) =>
            query.TrackCounts.Count > 0 ? query.TrackCounts.Min() : query.TrackCount;

        private int GetEffectiveMinimumFileCount(int trackCount) =>
            trackCount > 0 ? Math.Min(Settings.MinimumResponseFileCount, trackCount) : Settings.MinimumResponseFileCount;

        private SlskdSearchRequestBody CreateSearchData(string searchText, int trackCount, int? minimumResponseFileCount) => new()
        {
            Id = Guid.NewGuid().ToString(),
            FileLimit = Settings.FileLimit,
            FilterResponses = true,
            MaximumPeerQueueLength = Settings.MaximumPeerQueueLength,
            MinimumPeerUploadSpeed = (int)Math.Min((long)Settings.MinimumPeerUploadSpeed * 1024, int.MaxValue),
            MinimumResponseFileCount = minimumResponseFileCount ?? GetEffectiveMinimumFileCount(trackCount),
            ResponseLimit = Settings.ResponseLimit,
            SearchText = searchText,
            SearchTimeout = (int)(Settings.TimeoutInSeconds * 1000),
        };

        private HttpRequest CreateSearchRequest(SlskdSearchRequestBody searchData)
        {
            HttpRequestBuilder builder = new HttpRequestBuilder($"{Settings.BaseUrl}/api/v0/searches")
                .SetHeader("Content-Type", "application/json")
                .Post();

            if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
                builder.SetHeader("X-API-KEY", Settings.ApiKey);

            HttpRequest searchRequest = builder.Build();

            searchRequest.SetContent(JsonSerializer.Serialize(searchData));
            return searchRequest;
        }

        private async Task ExecuteSearchAsync(HttpRequest searchRequest, string searchId)
        {
            await _client.ExecuteAsync(searchRequest);
            await WaitOnSearchCompletionAsync(searchId, TimeSpan.FromSeconds(Settings.TimeoutInSeconds));
        }

        private HttpRequest CreateResultRequest(string searchId, SearchQuery query)
        {
            HttpRequestBuilder builder = new HttpRequestBuilder($"{Settings.BaseUrl}/api/v0/searches/{searchId}")
                .AddQueryParam("includeResponses", true);
            if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
                builder.SetHeader("X-API-KEY", Settings.ApiKey);

            HttpRequest request = builder.Build();

            TrackCountFilterType filterType = (TrackCountFilterType)Settings.TrackCountFilter;

            IReadOnlyList<int> editionTrackCounts = query.TrackCounts.Count > 0 ? query.TrackCounts : query.TrackCount > 0 ? [query.TrackCount] : [];
            int fewestTracks = GetFewestTracks(query);
            int effectiveMinimum = GetEffectiveMinimumFileCount(fewestTracks);
            int mostTracks = editionTrackCounts.Count > 0 ? editionTrackCounts.Max() : query.TrackCount;

            int minimumFiles = filterType switch
            {
                TrackCountFilterType.Exact or TrackCountFilterType.Lower or TrackCountFilterType.Unfitting
                    => Math.Max(effectiveMinimum, fewestTracks),
                _ => effectiveMinimum
            };

            int? maximumFiles = filterType switch
            {
                TrackCountFilterType.Exact => mostTracks,
                TrackCountFilterType.Unfitting => mostTracks + Math.Max(2, (int)Math.Ceiling(Math.Log(mostTracks) * 1.67)),
                _ => null
            };

            request.ContentSummary = JsonSerializer.Serialize(new SlskdSearchData(
                Artist: query.Artist,
                Album: query.Album ?? "",
                Interactive: query.Interactive,
                ExpandDirectory: query.ExpandDirectory,
                MinimumFiles: minimumFiles,
                MaximumFiles: maximumFiles,
                Tracks: query.Tracks.Take(50).ToList(),
                TrackDurations: query.TrackDurations.Count > 0 ? [.. query.TrackDurations] : null,
                TrackCounts: editionTrackCounts.Count > 0 ? [.. editionTrackCounts] : null));

            return request;
        }

        private async Task WaitOnSearchCompletionAsync(string searchId, TimeSpan timeout)
        {
            DateTime startedAt = DateTime.UtcNow;
            DateTime overallDeadline = startedAt + SearchStartupGrace + timeout + SearchDrainGrace + SearchQueueGrace;
            DateTime? timeoutAt = null;
            DateTime? drainEndsAt = null;
            string state = "Requested";

            while (true)
            {
                DateTime now = DateTime.UtcNow;

                if (now >= overallDeadline)
                {
                    _logger.Debug($"Search {searchId} did not complete before the overall deadline (state: {state})");
                    break;
                }

                if (timeoutAt != null && drainEndsAt == null && now >= timeoutAt)
                    drainEndsAt = now + SearchDrainGrace;
                else if (drainEndsAt != null && now >= drainEndsAt)
                {
                    _logger.Debug($"Search {searchId} still {state} after the search timeout; reading the results collected so far");
                    break;
                }

                JsonNode? searchStatus = await GetSearchResultsAsync(searchId);
                state = searchStatus?["state"]?.GetValue<string>() ?? state;

                if (IsSearchCompleted(state))
                    break;

                double delay;
                if (IsSearchInProgress(state))
                {
                    timeoutAt ??= DateTime.UtcNow + SearchStartupGrace + timeout;
                    int fileCount = searchStatus?["fileCount"]?.GetValue<int>() ?? 0;
                    double progress = Math.Clamp(fileCount / (double)Settings.FileLimit, 0.0, 1.0);
                    delay = drainEndsAt != null ? 1.0 : CalculateQuadraticDelay(progress);
                }
                else
                {
                    delay = 1.0;
                }

                await Task.Delay(TimeSpan.FromSeconds(delay));
            }
        }

        private static bool IsSearchCompleted(string state) =>
            state.Contains("Completed", StringComparison.OrdinalIgnoreCase);

        private static bool IsSearchInProgress(string state) =>
            state.Contains("InProgress", StringComparison.OrdinalIgnoreCase);

        private async Task<JsonNode?> GetSearchResultsAsync(string searchId)
        {
            HttpRequestBuilder builder = new HttpRequestBuilder($"{Settings.BaseUrl}/api/v0/searches/{searchId}");
            if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
                builder.SetHeader("X-API-KEY", Settings.ApiKey);

            HttpRequest searchResultsRequest = builder.Build();

            HttpResponse response = await _client.ExecuteAsync(searchResultsRequest);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.Warn($"Failed to fetch search results for ID {searchId}. Status: {response.StatusCode}, Content: {response.Content}");
                return null;
            }

            return JsonSerializer.Deserialize<JsonNode>(response.Content);
        }

        private static double CalculateQuadraticDelay(double progress)
        {
            const double a = 16;
            const double b = -16;
            const double c = 5;

            double delay = (a * Math.Pow(progress, 2)) + (b * progress) + c;
            return Math.Clamp(delay, 0.5, 5);
        }

        private static PrimaryAlbumType GetPrimaryAlbumType(string? albumType)
        {
            if (string.IsNullOrWhiteSpace(albumType))
                return PrimaryAlbumType.Album;

            PrimaryAlbumType? matchedType = PrimaryAlbumType.All
                .FirstOrDefault(t => t.Name.Equals(albumType, StringComparison.OrdinalIgnoreCase));

            return matchedType ?? PrimaryAlbumType.Album;
        }

        public async Task<IGrouping<string, SlskdFileData>?> ExpandDirectory(string username, string directoryPath, SlskdFileData originalTrack)
        {
            try
            {
                HttpRequestBuilder builder = new HttpRequestBuilder($"{Settings.BaseUrl}/api/v0/users/{Uri.EscapeDataString(username)}/directory")
                    .SetHeader("Content-Type", "application/json")
                    .Post();

                if (!string.IsNullOrWhiteSpace(Settings.ApiKey))
                    builder.SetHeader("X-API-KEY", Settings.ApiKey);

                HttpRequest request = builder.Build();

                request.SetContent(JsonSerializer.Serialize(new { directory = directoryPath }));
                request.SuppressHttpError = true;

                HttpResponse response = await _client.ExecuteAsync(request);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    SlskdDirectoryApiResponse[]? directoryResponse = JsonSerializer.Deserialize<SlskdDirectoryApiResponse[]>(response.Content, _jsonOptions);

                    if (directoryResponse == null || directoryResponse.Length == 0)
                        return null;

                    string originalExtension = originalTrack.Extension?.ToLowerInvariant() ?? "";

                    List<SlskdFileData> directoryFiles = [.. directoryResponse
                        .Where(d => d.Files?.Count > 0)
                        .SelectMany(d => d.Files.Select(f => (Dir: string.IsNullOrEmpty(d.Name) ? directoryPath : d.Name, File: f)))
                        .Where(x => AudioFormatHelper.GetAudioCodecFromExtension(Path.GetExtension(x.File.Filename)) != AudioFormat.Unknown)
                        .Select(x =>
                        {
                            SlskdDirectoryApiFile f = x.File;
                            string fileExtension = Path.GetExtension(f.Filename)?.TrimStart('.').ToLowerInvariant() ?? "";
                            bool useSeed = fileExtension == originalExtension && f.BitRate == null && f.BitDepth == null && f.Length == null && f.SampleRate == null;

                            return new SlskdFileData(
                                Filename: $"{x.Dir}\\{f.Filename}",
                                BitRate: useSeed ? originalTrack.BitRate : f.BitRate,
                                BitDepth: useSeed ? originalTrack.BitDepth : f.BitDepth,
                                Size: f.Size,
                                Length: useSeed ? originalTrack.Length : f.Length,
                                Extension: fileExtension,
                                SampleRate: useSeed ? originalTrack.SampleRate : f.SampleRate,
                                Code: f.Code,
                                IsLocked: false
                            );
                        })];

                    if (directoryFiles.Count != 0)
                    {
                        List<IGrouping<string, SlskdFileData>> merged = SlskdTextProcessor.MergeDiscSubdirectories(
                            directoryFiles.GroupBy(f => SlskdTextProcessor.GetDirectoryFromFilename(f.Filename)));
                        if (merged.Count > 0)
                            return merged[0];
                    }
                }
                else
                {
                    _logger.Debug($"Directory API returned {response.StatusCode} for {username}:{directoryPath}");
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Error expanding directory {username}:{directoryPath}");
            }

            return null;
        }
    }
}
