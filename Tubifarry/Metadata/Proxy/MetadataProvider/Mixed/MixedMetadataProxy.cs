using FuzzySharp;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;
using System.Reflection;

namespace Tubifarry.Metadata.Proxy.MetadataProvider.Mixed
{
    [Proxy(ProxyMode.Public)]
    [ProxyFor(typeof(IProvideArtistInfo))]
    [ProxyFor(typeof(IProvideAlbumInfo))]
    [ProxyFor(typeof(ISearchForNewArtist))]
    [ProxyFor(typeof(ISearchForNewAlbum))]
    [ProxyFor(typeof(ISearchForNewEntity))]
    [ProxyFor(typeof(IMetadataRequestBuilder))]
    public class MixedMetadataProxy : MixedProxyBase<MixedMetadataProxySettings>
    {
        public override string Name => "MetaMix";

        private const int ALBUM_SIMILARITY_THRESHOLD = 60;
        private const int ARTIST_SIMILARITY_THRESHOLD = 70;
        private const int DEFAULT_PRIORITY = 50;
        private const int MIN_QUERY_LENGTH = 5;

        private readonly IArtistService _artistService;
        private readonly IProvideAdaptiveThreshold _adaptiveThreshold;

        public MixedMetadataProxy(Lazy<IProxyService> proxyService, IProvideAdaptiveThreshold adaptiveThreshold, IArtistService artistService, Logger logger) : base(proxyService, logger)
        {
            _adaptiveThreshold = adaptiveThreshold;
            _artistService = artistService;
        }

        #region Proxy Methods

        public Tuple<string, Album, List<ArtistMetadata>> GetAlbumInfo(string id)
        {
            List<ProxyCandidate> candidates = GetCandidateProxies(ActiveSettings, x => x.CanHandleId(id), typeof(IProvideAlbumInfo));

            if (candidates.Count == 0)
                throw new NotImplementedException($"No proxy available to handle album id: {id}");

            ProxyCandidate selected = candidates[0];
            _logger.Trace($"GetAlbumInfo: Using proxy {selected.Proxy.Name} with priority {selected.Priority} for album id {id}");

            return InvokeProxyMethod<Tuple<string, Album, List<ArtistMetadata>>>(selected.Proxy, nameof(GetAlbumInfo), id);
        }

        public HashSet<string> GetChangedAlbums(DateTime startTime) =>
            GetChanged(x => InvokeProxyMethod<HashSet<string>>(x, nameof(GetChangedAlbums), startTime));

        public Artist GetArtistInfo(string lidarrId, int metadataProfileId)
        {
            _logger.Trace($"Fetching artist info for Lidarr ID: {lidarrId} with Metadata Profile ID: {metadataProfileId}");

            Artist baseArtist = _artistService.FindById(lidarrId);
            HashSet<IProxy> usedProxies = [];

            List<Artist> newArtists = ExecuteArtistSearch(ActiveSettings, lidarrId, metadataProfileId, baseArtist, usedProxies);
            Dictionary<IProxy, List<Album>> proxyAlbumMap = BuildProxyAlbumMap(baseArtist);

            return MergeAllArtistData(newArtists, baseArtist, lidarrId, proxyAlbumMap, usedProxies);
        }

        public HashSet<string> GetChangedArtists(DateTime startTime) =>
            GetChanged(x => InvokeProxyMethod<HashSet<string>>(x, nameof(GetChangedArtists), startTime));

        public List<Artist> SearchForNewArtist(string artistName) =>
            new ProxyDecisionHandler<Artist>(
                mixedProxy: this,
                settings: ActiveSettings,
                searchExecutor: proxy => InvokeProxyMethod<List<Artist>>(proxy, nameof(SearchForNewArtist), artistName),
                containsItem: ContainsArtist,
                isValidQuery: () => IsValidQuery(artistName),
                supportSelector: s => s.CanHandleSearch(artistName: artistName),
                interfaceType: typeof(ISearchForNewArtist)
                ).ExecuteSearch();

        public List<Album> SearchForNewAlbum(string albumTitle, string artistName) =>
            new ProxyDecisionHandler<Album>(
                mixedProxy: this,
                settings: ActiveSettings,
                searchExecutor: proxy => InvokeProxyMethod<List<Album>>(proxy, nameof(SearchForNewAlbum), albumTitle, artistName),
                containsItem: ContainsAlbum,
                isValidQuery: () => IsValidQuery(albumTitle, artistName),
                supportSelector: s => s.CanHandleSearch(albumTitle, artistName),
                interfaceType: typeof(ISearchForNewAlbum)
            ).ExecuteSearch();

        public List<Album> SearchForNewAlbumByRecordingIds(List<string> recordingIds) =>
            new ProxyDecisionHandler<Album>(
                mixedProxy: this,
                settings: ActiveSettings,
                searchExecutor: proxy => InvokeProxyMethod<List<Album>>(proxy, nameof(SearchForNewAlbumByRecordingIds), recordingIds),
                containsItem: ContainsAlbum,
                isValidQuery: () => true,
                supportSelector: s => s.CanHandleIRecordingIds([.. recordingIds]),
                interfaceType: typeof(ISearchForNewAlbum)
            ).ExecuteSearch();

        public List<object> SearchForNewEntity(string albumTitle) =>
            new ProxyDecisionHandler<object>(
                mixedProxy: this,
                settings: ActiveSettings,
                searchExecutor: proxy => InvokeProxyMethod<List<object>>(proxy, nameof(SearchForNewEntity), albumTitle),
                containsItem: ContainsEntity,
                isValidQuery: () => IsValidQuery(albumTitle),
                supportSelector: s => s.CanHandleSearch(albumTitle: albumTitle),
                interfaceType: typeof(ISearchForNewEntity)
            ).ExecuteSearch();

        private List<Artist> ExecuteArtistSearch(MixedMetadataProxySettings settings, string lidarrId, int metadataProfileId, Artist? baseArtist, HashSet<IProxy> usedProxies) =>
            new ProxyDecisionHandler<Artist>(
                mixedProxy: this,
                settings: settings,
                searchExecutor: proxy => ExecuteSingleProxyArtistSearch(proxy, lidarrId, metadataProfileId, baseArtist, usedProxies),
                containsItem: ContainsArtistInfo,
                isValidQuery: null,
                supportSelector: s => DetermineSupportLevel(settings, s, lidarrId, baseArtist),
                interfaceType: typeof(IProvideArtistInfo)
                ).ExecuteSearch();

        public IHttpRequestBuilderFactory GetRequestBuilder()
        {
            List<ProxyCandidate> candidates = GetCandidateProxies(ActiveSettings, _ => MetadataSupportLevel.Supported, typeof(IMetadataRequestBuilder));

            if (candidates.Count == 0)
                throw new InvalidOperationException("No proxy available to handle IMetadataRequestBuilder");

            return InvokeProxyMethod<IHttpRequestBuilderFactory>(candidates[0].Proxy, nameof(GetRequestBuilder));
        }

        #endregion Proxy Methods

        private MixedMetadataProxySettings ActiveSettings => Settings ?? new();

        private List<Artist> ExecuteSingleProxyArtistSearch(IProxy proxy, string lidarrId, int metadataProfileId, Artist? baseArtist, HashSet<IProxy> usedProxies)
        {
            ISupportMetadataMixing mixingProxy = (ISupportMetadataMixing)proxy;
            _logger.Debug($"Checking proxy: {proxy.Name}");

            Artist? proxyArtist = TryGetArtistFromProxy(proxy, mixingProxy, lidarrId, metadataProfileId, baseArtist);

            if (HasValidAlbumData(proxyArtist))
            {
                _logger.Trace($"Proxy {proxy.Name} retrieved {proxyArtist!.Albums!.Value.Count} albums.");
                usedProxies.Add(proxy);
            }

            return [proxyArtist!];
        }

        private Artist? TryGetArtistFromProxy(IProxy proxy, ISupportMetadataMixing mixingProxy,
            string lidarrId, int metadataProfileId, Artist? baseArtist)
        {
            try
            {
                if (mixingProxy.CanHandleId(lidarrId) == MetadataSupportLevel.Supported)
                {
                    _logger.Debug($"Proxy {proxy.Name} can handle ID {lidarrId} directly.");
                    return InvokeProxyMethod<Artist>(proxy, nameof(GetArtistInfo), lidarrId, metadataProfileId);
                }

                if (baseArtist?.Metadata?.Value?.Links != null)
                {
                    _logger.Trace($"Checking if proxy {proxy.Name} supports links for base artist {baseArtist.Name}");
                    string? proxyID = mixingProxy.SupportsLink(baseArtist.Metadata.Value.Links);
                    if (proxyID != null)
                    {
                        _logger.Debug($"Proxy {proxy.Name} found matching link-based ID: {proxyID}");
                        return InvokeProxyMethod<Artist>(proxy, nameof(GetArtistInfo), proxyID, metadataProfileId);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Proxy {proxy.Name} failed to get artist info for {lidarrId}.");
            }
            return null;
        }

        private MetadataSupportLevel DetermineSupportLevel(MixedMetadataProxySettings settings, ISupportMetadataMixing supportMixing, string lidarrId, Artist? baseArtist)
        {
            if (supportMixing.CanHandleId(lidarrId) == MetadataSupportLevel.Supported)
                return MetadataSupportLevel.Supported;

            if (settings.PopulateWithMultipleProxies == true)
            {
                if (supportMixing.SupportsLink(baseArtist?.Metadata?.Value?.Links ?? []) != null || settings.TryFindArtist == true)
                    return MetadataSupportLevel.ImplicitSupported;
            }

            _logger.Trace($"Support selector: {supportMixing.Name} does not support {lidarrId}");
            return MetadataSupportLevel.Unsupported;
        }

        private Dictionary<IProxy, List<Album>> BuildProxyAlbumMap(Artist? baseArtist)
        {
            Dictionary<IProxy, List<Album>> proxyAlbumMap = [];

            if (baseArtist?.Albums?.Value?.Any() != true)
                return proxyAlbumMap;

            _logger.Trace($"Base artist has {baseArtist.Albums.Value.Count} albums, checking proxy support...");

            foreach (Album? album in baseArtist.Albums.Value)
            {
                IProxy? candidate = FindProxyForAlbum(album.ForeignAlbumId);
                if (candidate != null)
                {
                    _logger.Trace($"Album '{album.Title}' is supported by proxy: {candidate.Name}");
                    proxyAlbumMap.TryAdd(candidate, []);
                    proxyAlbumMap[candidate].Add(album);
                }
            }

            return proxyAlbumMap;
        }

        private IProxy? FindProxyForAlbum(string foreignAlbumId) =>
            ProxyService.Value.ActiveProxies
                .OfType<ISupportMetadataMixing>()
                .Cast<IProxy>()
                .FirstOrDefault(p => ((ISupportMetadataMixing)p).CanHandleId(foreignAlbumId) == MetadataSupportLevel.Supported);

        private Artist MergeAllArtistData(List<Artist> newArtists, Artist? baseArtist, string lidarrId,
            Dictionary<IProxy, List<Album>> proxyAlbumMap, HashSet<IProxy> usedProxies)
        {
            List<Artist> validArtists = newArtists.Where(x => x != null).ToList();
            Artist? mergedArtist = validArtists.Find(x => x.ForeignArtistId == lidarrId)
                ?? baseArtist ?? validArtists.FirstOrDefault();

            if (mergedArtist == null)
                return null!;

            AddAlbumsFromUnusedProxies(mergedArtist, proxyAlbumMap, usedProxies);
            MergeAdditionalArtists(mergedArtist, validArtists);
            if (mergedArtist.Albums?.Value != null)
                mergedArtist.Albums = mergedArtist.Albums.Value.Select(album => album.Id == 0 ? album : ToRemoteAlbum(album)).ToList();

            _logger.Info($"Final merged artist: {mergedArtist.Name} with {mergedArtist.Albums?.Value?.Count ?? 0} albums.");
            return mergedArtist;
        }

        private void AddAlbumsFromUnusedProxies(Artist mergedArtist, Dictionary<IProxy, List<Album>> proxyAlbumMap, HashSet<IProxy> usedProxies)
        {
            foreach ((IProxy proxy, List<Album> albums) in proxyAlbumMap.Where(kvp => !usedProxies.Contains(kvp.Key)))
            {
                _logger.Debug($"Adding old albums from proxy {proxy.Name} to merged artist {mergedArtist.Name}");
                AddOldAlbums(mergedArtist, albums);
            }
        }

        private static void MergeAdditionalArtists(Artist mergedArtist, List<Artist> validArtists) =>
            validArtists.Where(a => a != mergedArtist).ToList()
            .ForEach(artist => MergeArtists(mergedArtist, artist));

        internal List<ProxyCandidate> GetCandidateProxies(MixedMetadataProxySettings settings, Func<ISupportMetadataMixing, MetadataSupportLevel> supportSelector, Type interfaceType)
        {
            List<KeyValuePair<string, string>> priorities = [.. settings.Priotities];
            List<ProxyCandidate> candidates = ProxyService.Value.ActiveProxies
                .Where(p => p != this && (p is ISupportMetadataMixing || SupportsInterface(p, interfaceType)))
                .Select(p => CreateProxyCandidate(p, priorities, supportSelector))
                .Where(c => c.Support != MetadataSupportLevel.Unsupported)
                .ToList();

            if (candidates.Count == 0)
                return candidates;

            BoostInternalProxyPriorities(candidates);
            return [.. candidates.OrderByDescending(c => c.Support).ThenBy(c => c.Priority)];
        }

        private static ProxyCandidate CreateProxyCandidate(IProxy proxy, List<KeyValuePair<string, string>> priorities, Func<ISupportMetadataMixing, MetadataSupportLevel> supportSelector) => new()
        {
            Proxy = proxy,
            Priority = GetPriority(priorities, proxy.Name ?? string.Empty),
            Support = (proxy is ISupportMetadataMixing mixingProxy) ? supportSelector(mixingProxy) : MetadataSupportLevel.Supported
        };

        private static void BoostInternalProxyPriorities(List<ProxyCandidate> candidates)
        {
            int maxPriority = candidates.Max(c => c.Priority);
            foreach (ProxyCandidate? candidate in candidates.Where(c => c.Proxy.GetProxyMode() == ProxyMode.Internal))
                candidate.Priority = maxPriority;
        }

        private HashSet<string> GetChanged(Func<IProxy, HashSet<string>> func)
        {
            HashSet<string> result = [];
            List<ProxyCandidate> candidates = GetCandidateProxies(ActiveSettings, x => x.CanHandleChanged(), null!);

            foreach (IProxy? proxy in candidates.Select(c => c.Proxy))
            {
                try
                {
                    HashSet<string> changed = func(proxy);
                    if (changed != null)
                        result.UnionWith(changed);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"GetChanged: Exception from proxy {proxy.Name ?? "Unknown"}");
                }
            }

            return result;
        }

        internal int CalculateThreshold(MixedMetadataProxySettings settings, string proxyName, int aggregatedCount)
        {
            if (!settings.DynamicThresholdMode)
                return GetThreshold(aggregatedCount);

            _adaptiveThreshold.LoadConfig(settings.WeightsPath);
            return _adaptiveThreshold.GetDynamicThreshold(proxyName, aggregatedCount);
        }

        internal void UpdateMetrics(MixedMetadataProxySettings settings, string proxyName, double responseTimeMs, int newCount, bool success)
        {
            if (settings.DynamicThresholdMode)
                _adaptiveThreshold.LoadConfig(settings.WeightsPath);
            _adaptiveThreshold.UpdateMetrics(proxyName, responseTimeMs, newCount, success);
        }

        #region Utility Methods

        private static int GetPriority(List<KeyValuePair<string, string>> priorities, string proxyName)
        {
            if (string.IsNullOrWhiteSpace(proxyName))
                return DEFAULT_PRIORITY;

            KeyValuePair<string, string> matchingPriority = priorities
                .FirstOrDefault(x => string.Equals(x.Key, proxyName, StringComparison.OrdinalIgnoreCase));

            return !string.IsNullOrWhiteSpace(matchingPriority.Value) && int.TryParse(matchingPriority.Value, out int priority)
                ? priority
                : DEFAULT_PRIORITY;
        }

        private static int GetThreshold(int aggregatedCount) => aggregatedCount switch
        {
            < 10 => 5,
            < 50 => 3,
            _ => 1
        };

        private static bool SupportsInterface(IProxy proxy, Type interfaceType) =>
            proxy.GetType().GetCustomAttributes<ProxyForAttribute>()
            .Any(attr => attr.OriginalInterface == interfaceType);

        private static bool HasValidAlbumData(Artist? artist) =>
            artist?.Albums?.Value != null && artist.Albums.Value.Count > 0;

        private static bool IsValidQuery(params string[] queries) =>
            !queries.Any(query => string.IsNullOrWhiteSpace(query) ||
                                 query.Length < MIN_QUERY_LENGTH ||
                                 !query.Any(char.IsLetter));

        private static bool ContainsAlbum(List<Album> albums, Album newAlbum) =>
            albums.Any(album => Fuzz.Ratio(album.Title, newAlbum.Title) > ALBUM_SIMILARITY_THRESHOLD);

        private static bool ContainsArtist(List<Artist> artists, Artist newArtist) =>
            artists.Any(artist => Fuzz.Ratio(artist.Name, newArtist.Name) > ARTIST_SIMILARITY_THRESHOLD);

        private static bool ContainsArtistInfo(List<Artist> artists, Artist newArtist)
        {
            if (artists.Count == 0 || newArtist?.Albums?.Value == null)
                return false;

            return newArtist.Albums.Value.All(album =>
                artists.Any(existing => existing.Albums?.Value != null &&
                                      ContainsAlbum(existing.Albums.Value, album)));
        }

        private static bool ContainsEntity(List<object> entities, object newEntity) => newEntity switch
        {
            Album newAlbum => ContainsAlbum(entities.OfType<Album>().ToList(), newAlbum),
            Artist newArtist => ContainsArtist(entities.OfType<Artist>().ToList(), newArtist),
            _ => entities.Any(e => string.Equals(e.ToString(), newEntity.ToString(), StringComparison.Ordinal))
        };

        private static Artist MergeArtists(Artist baseArtist, Artist newArtist)
        {
            if (newArtist.Albums?.Value == null)
                return baseArtist;

            EnsureAlbumsCollection(baseArtist);
            MergeLinks(baseArtist, newArtist);
            MergeAlbums(baseArtist, newArtist);

            return baseArtist;
        }

        private static void EnsureAlbumsCollection(Artist artist) =>
            artist.Albums ??= new LazyLoaded<List<Album>>([]);

        private static void MergeLinks(Artist baseArtist, Artist newArtist)
        {
            List<Links>? newLinks = newArtist.Metadata?.Value?.Links?
                .Where(newLink => baseArtist.Metadata?.Value?.Links?.Any(baseLink =>
                    string.Equals(baseLink.Url, newLink.Url, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(baseLink.Name, newLink.Name, StringComparison.OrdinalIgnoreCase)) == false)
                .ToList();

            if (newLinks?.Any() == true)
                baseArtist.Metadata?.Value?.Links?.AddRange(newLinks);
        }

        private static void MergeAlbums(Artist baseArtist, Artist newArtist)
        {
            IEnumerable<Album> uniqueAlbums = newArtist.Albums!.Value
                .Where(album => !ContainsAlbum(baseArtist.Albums!.Value, album));

            baseArtist.Albums = baseArtist.Albums.Value.Union(uniqueAlbums).ToList();
        }

        private static Artist AddOldAlbums(Artist artist, List<Album> oldAlbums)
        {
            EnsureAlbumsCollection(artist);
            IEnumerable<Album> uniqueOldAlbums = oldAlbums.Where(album => !ContainsAlbum(artist.Albums!.Value, album)).Select(ToRemoteAlbum);
            artist.Albums = artist.Albums.Value.Union(uniqueOldAlbums).ToList();
            return artist;
        }

        private static Album ToRemoteAlbum(Album album)
        {
            Album remote = new();
            remote.UseMetadataFrom(album);
            return remote;
        }

        #endregion Utility Methods
    }
}