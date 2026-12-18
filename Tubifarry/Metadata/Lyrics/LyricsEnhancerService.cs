using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using LidarrHttp = NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.Extras.Metadata.Files;
using NzbDrone.Core.Extras.Others;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using Tubifarry.Core.Records;
using Tubifarry.Metadata.Lyrics.Converters;

namespace Tubifarry.Metadata.Lyrics
{
    public interface ILyricsEnhancerService
    {
        void Execute(LyricsUpdateCommand message, LyricsEnhancerSettings settings);
        MetadataFileResult? TrackMetadata(Artist artist, TrackFile trackFile, LyricsEnhancerSettings settings);
        string GetFilenameAfterMove(Artist artist, TrackFile trackFile, MetadataFile metadataFile);
    }

    public class LyricsEnhancerService : ILyricsEnhancerService
    {
        private const int SqlBatchSize = 500;
        private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan GeniusTimeout = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan DelayBetweenTracks = TimeSpan.FromMilliseconds(250);

        private readonly Logger _logger;
        private readonly HttpClient _httpClient;
        private readonly LidarrHttp.IHttpClient _pageClient;
        private readonly IRootFolderWatchingService _rootFolderWatchingService;
        private readonly IArtistService _artistService;
        private readonly IDiskProvider _diskProvider;
        private readonly TrackFileRepositoryHelper _trackFileRepositoryHelper;
        private readonly IMediaFileService _mediaFileService;
        private readonly LyricsUpgrader _lyricsUpgrader;
        private readonly EmbeddedLyricsTracker _embeddedLyricsTracker;

        public LyricsEnhancerService(
            HttpClient httpClient,
            LidarrHttp.IHttpClient pageClient,
            Logger logger,
            IRootFolderWatchingService rootFolderWatchingService,
            ILyricFileService lyricFileService,
            IArtistService artistService,
            IDiskProvider diskProvider,
            IMainDatabase database,
            IEventAggregator eventAggregator,
            ITrackRepository trackRepository,
            IExtraFileService<OtherExtraFile> otherExtraFileService,
            IMetadataFileService metadataFileService,
            IMediaFileService mediaFileService,
            IRecycleBinProvider recycleBinProvider)
        {
            _logger = logger;
            _httpClient = httpClient;
            _pageClient = pageClient;
            _rootFolderWatchingService = rootFolderWatchingService;
            _artistService = artistService;
            _diskProvider = diskProvider;
            _mediaFileService = mediaFileService;
            _trackFileRepositoryHelper = new TrackFileRepositoryHelper(database, eventAggregator, trackRepository, lyricFileService, otherExtraFileService, metadataFileService, logger);
            _lyricsUpgrader = new LyricsUpgrader(_trackFileRepositoryHelper, lyricFileService, diskProvider, recycleBinProvider, logger);
            _embeddedLyricsTracker = new EmbeddedLyricsTracker(lyricFileService);
        }

        public void Execute(LyricsUpdateCommand message, LyricsEnhancerSettings settings)
        {
            if (!settings.EnableScheduledUpdates)
            {
                _logger.Debug("Scheduled lyrics updates are disabled in settings");
                message.SetCompletionMessage("Lyrics updates are disabled");
                return;
            }

            try
            {
                LyricsProviderManager providers = new(_httpClient, _pageClient, _logger, settings);
                _logger.ProgressInfo("Starting scheduled lyrics update");

                LyricsUpdateResult total = new();
                int processed = 0;
                int lastId = 0;

                while (true)
                {
                    List<TrackFile> batch = _trackFileRepositoryHelper.GetTracksWithoutLrcFilesBatch(lastId, SqlBatchSize);
                    if (batch.Count == 0)
                        break;

                    total.Add(ProcessTrackBatch(batch, settings, providers));
                    processed += batch.Count;
                    lastId = batch.Max(trackFile => trackFile.Id);
                    _logger.Debug($"Progress: {processed} tracks without lyrics processed");
                }

                if (settings.OverwriteExistingLrcFiles)
                    total.Add(_lyricsUpgrader.UpgradeAll(settings, (artist, trackFile) => FetchTrackLyrics(artist, trackFile, settings, providers)));

                if (processed == 0 && total.Checked == 0)
                {
                    _logger.Info("All tracks in database have lyric file entries");
                    message.SetCompletionMessage("All tracks have lyrics entries");
                    return;
                }

                string completionMsg = $"Lyrics update completed: {total.Created} created, {total.Upgraded} upgraded, {total.Synced} synced, {total.Failed} not found.";
                _logger.Info(completionMsg);
                message.SetCompletionMessage(completionMsg);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error during scheduled lyrics update execution");
                message.SetCompletionMessage($"Lyrics update failed: {ex.Message}");
            }
        }

        public MetadataFileResult? TrackMetadata(Artist artist, TrackFile trackFile, LyricsEnhancerSettings settings)
        {
            if (LyricsHelper.LyricFileExistsOnDisk(trackFile.Path, _diskProvider) || !LyricsHelper.NeedsLyrics(trackFile, settings, false, _logger))
            {
                _logger.Trace($"Lyrics already exist: {trackFile.Path}");
                return null;
            }

            return FetchTrackLyrics(artist, trackFile, settings, new LyricsProviderManager(_httpClient, _pageClient, _logger, settings));
        }

        public string GetFilenameAfterMove(Artist artist, TrackFile trackFile, MetadataFile metadataFile)
        {
            if (metadataFile.Type == MetadataType.TrackMetadata)
            {
                string extension = Path.GetExtension(metadataFile.RelativePath);
                if (string.IsNullOrEmpty(extension))
                    extension = LyricsHelper.LrcExtension;
                return Path.ChangeExtension(trackFile.Path, extension);
            }

            _logger.Trace("Unknown track file metadata: {0}", metadataFile.RelativePath);
            return Path.Combine(artist.Path, metadataFile.RelativePath);
        }

        private LyricsUpdateResult ProcessTrackBatch(List<TrackFile> batch, LyricsEnhancerSettings settings, LyricsProviderManager providers)
        {
            LyricsUpdateResult result = new();
            bool embedOnly = (LyricOptions)settings.LrcFileOptions == LyricOptions.Disabled;

            foreach (TrackFile trackFile in batch)
            {
                try
                {
                    Artist? artist = trackFile.Artist?.Value ?? _artistService.GetArtist(trackFile.Tracks?.Value?.FirstOrDefault()?.Artist?.Value?.Id ?? 0);
                    if (artist == null)
                    {
                        _logger.Debug($"Could not find artist for track file: {trackFile.Path}");
                        result.Failed++;
                        continue;
                    }

                    if (LyricsHelper.TryFindLyricFileOnDisk(trackFile.Path, _diskProvider, out string existingLyricPath))
                    {
                        RegisterLyricFile(artist, trackFile, artist.Path.GetRelativePath(existingLyricPath));
                        result.Synced++;
                        continue;
                    }

                    if (!LyricsHelper.NeedsLyrics(trackFile, settings, settings.OverwriteExistingLrcFiles, _logger) || (embedOnly && !_embeddedLyricsTracker.IsCheckDue(trackFile, settings.UpdateInterval)))
                    {
                        result.Synced++;
                        continue;
                    }

                    _logger.ProgressTrace($"Searching lyrics for: {trackFile.Tracks?.Value?.FirstOrDefault()?.Title ?? Path.GetFileName(trackFile.Path)}");

                    SyncLevel embeddedBefore = LyricsHelper.GetEmbeddedSyncLevel(trackFile.Path, _logger);
                    MetadataFileResult? metadataResult = FetchTrackLyrics(artist, trackFile, settings, providers);
                    Thread.Sleep(DelayBetweenTracks);
                    if (metadataResult != null && !string.IsNullOrEmpty(metadataResult.Contents))
                    {
                        _diskProvider.WriteAllText(Path.Combine(artist.Path, metadataResult.RelativePath), metadataResult.Contents);
                        RegisterLyricFile(artist, trackFile, metadataResult.RelativePath);
                        result.Created++;
                    }
                    else if (LyricsHelper.GetEmbeddedSyncLevel(trackFile.Path, _logger) > embeddedBefore)
                    {
                        _embeddedLyricsTracker.Reset(trackFile);
                        result.Created++;
                    }
                    else
                    {
                        _logger.Trace($"No lyrics found for: {trackFile.Path}");
                        result.Failed++;
                    }

                    if (embedOnly)
                        _embeddedLyricsTracker.MarkChecked(trackFile);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"Error processing track: {trackFile.Path}");
                    result.Failed++;
                }
            }

            return result;
        }

        private void RegisterLyricFile(Artist artist, TrackFile trackFile, string relativePath)
        {
            _trackFileRepositoryHelper.CreateAndUpsertLyricFile(artist, trackFile, relativePath);
            _logger.Trace($"Registered lyric file in database: {relativePath}");
        }

        private MetadataFileResult? FetchTrackLyrics(Artist artist, TrackFile trackFile, LyricsEnhancerSettings settings, LyricsProviderManager providers)
        {
            if (!_diskProvider.FileExists(trackFile.Path))
            {
                _logger.Warn($"Track file does not exist: {trackFile.Path}");
                return null;
            }

            try
            {
                return ProcessTrackLyricsAsync(artist, trackFile, settings, providers).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Error processing lyrics for track: {trackFile.Path}");
                return null;
            }
        }

        private async Task<MetadataFileResult?> ProcessTrackLyricsAsync(Artist artist, TrackFile trackFile, LyricsEnhancerSettings settings, LyricsProviderManager providers)
        {
            TrackInfo? trackInfo = LyricsHelper.ExtractTrackInfo(trackFile, artist, _logger);
            if (trackInfo == null)
                return null;

            Lyric? lyric = await FetchLyricsAsync(trackInfo, settings, providers);
            if (lyric == null)
            {
                _logger.Trace($"No lyrics found for track: {trackInfo.Title} by {trackInfo.Artist}");
                return null;
            }

            EmbedLyrics(lyric, trackFile, settings);

            (string Content, string Extension)? lyricsFile = CreateLyricsFile(lyric, trackInfo, settings);
            if (lyricsFile == null)
                return null;

            string relativePath = Path.ChangeExtension(artist.Path.GetRelativePath(trackFile.Path), lyricsFile.Value.Extension);
            return new MetadataFileResult(relativePath, lyricsFile.Value.Content);
        }

        private async Task<Lyric?> FetchLyricsAsync(TrackInfo trackInfo, LyricsEnhancerSettings settings, LyricsProviderManager providers)
        {
            SyncLevel desiredLevel = LyricsSyncLevel.Preferred(settings);
            Lyric? bestSoFar = null;

            foreach ((bool Enabled, Func<CancellationToken, Task<Lyric?>> Fetch, string Name, TimeSpan Timeout) provider in EnumerateProviders(trackInfo, settings, providers))
            {
                if (!provider.Enabled)
                    continue;

                Lyric? lyric = await FetchWithTimeoutAsync(provider.Fetch, provider.Name, provider.Timeout, trackInfo);
                if (lyric == null)
                    continue;

                if (!LyricsHelper.IsMatch(lyric, trackInfo.Artist, trackInfo.Title, trackInfo.DurationSeconds))
                {
                    _logger.Debug($"Ignoring {provider.Name} lyrics for '{lyric.Title}' by '{lyric.Artist}' ({lyric.Duration}s), they do not match '{trackInfo.Title}' by '{trackInfo.Artist}' ({trackInfo.DurationSeconds}s)");
                    continue;
                }

                SyncLevel level = LyricsSyncLevel.Of(lyric);
                if (level >= desiredLevel)
                {
                    _logger.Trace($"Using {level} lyrics from {provider.Name} (desired: {desiredLevel})");
                    return lyric;
                }

                if (bestSoFar == null || level > LyricsSyncLevel.Of(bestSoFar))
                {
                    _logger.Trace($"{provider.Name} returned {level} lyrics, keeping as fallback while searching for {desiredLevel}");
                    bestSoFar = lyric;
                }
            }

            if (bestSoFar != null)
                _logger.Trace($"No provider returned {desiredLevel} lyrics, falling back to {LyricsSyncLevel.Of(bestSoFar)}");

            return bestSoFar;
        }

        private async Task<Lyric?> FetchWithTimeoutAsync(Func<CancellationToken, Task<Lyric?>> fetch, string providerName, TimeSpan limit, TrackInfo trackInfo)
        {
            using CancellationTokenSource timeout = new(limit);
            try
            {
                return await fetch(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.Debug($"{providerName} did not answer in time for '{trackInfo.Title}' by '{trackInfo.Artist}'");
                return null;
            }
        }

        private static IEnumerable<(bool Enabled, Func<CancellationToken, Task<Lyric?>> Fetch, string Name, TimeSpan Timeout)> EnumerateProviders(TrackInfo track, LyricsEnhancerSettings settings, LyricsProviderManager providers)
        {
            yield return (settings.LrcLibEnabled,
                token => providers.FetchFromLrcLibAsync(track.Artist, track.Title, track.Album, track.DurationSeconds, token), "LRCLIB", ProviderTimeout);
            yield return (settings.BinimumEnabled,
                token => providers.FetchFromBinimumAsync(track.Artist, track.Title, track.Album, track.DurationSeconds, token), "Binimum", ProviderTimeout);
            yield return (settings.LyricsPlusEnabled,
                token => providers.FetchFromLyricsPlusAsync(track.Artist, track.Title, track.Album, track.DurationSeconds, token), "LyricsPlus", ProviderTimeout);
            yield return (settings.UnisonEnabled,
                token => providers.FetchFromUnisonAsync(track.Artist, track.Title, track.Album, track.DurationSeconds, token), "Unison", ProviderTimeout);
            yield return (settings.NetEaseEnabled,
                token => providers.FetchFromNetEaseAsync(track.Artist, track.Title, track.DurationSeconds, token), "NetEase", ProviderTimeout);
            yield return (settings.GeniusEnabled && !string.IsNullOrWhiteSpace(settings.GeniusApiKey),
                token => providers.FetchFromGeniusAsync(track.Artist, track.Title, token), "Genius", GeniusTimeout);
        }

        private void EmbedLyrics(Lyric lyric, TrackFile trackFile, LyricsEnhancerSettings settings)
        {
            LyricOptions option = (LyricOptions)settings.LyricEmbeddingOption;
            if (option == LyricOptions.Disabled)
                return;

            SyncLevel embedded = LyricsHelper.GetEmbeddedSyncLevel(trackFile.Path, _logger);
            if (embedded != SyncLevel.None && !settings.OverwriteExistingLrcFiles)
                return;

            string? lyricsToEmbed = LyricsHelper.GetLyricsContent(lyric, option);
            if (LyricsSyncLevel.Of(lyricsToEmbed, LyricsHelper.LrcExtension) <= embedded)
                return;

            bool wasModified = LyricsHelper.EmbedLyricsInAudioFile(trackFile.Path, lyricsToEmbed!, _logger, _rootFolderWatchingService);
            if (wasModified && trackFile.Id > 0)
                UpdateTrackFileAfterEmbed(trackFile);
        }

        private void UpdateTrackFileAfterEmbed(TrackFile trackFile)
        {
            try
            {
                FileInfo fileInfo = new(trackFile.Path);
                trackFile.Size = fileInfo.Length;
                trackFile.Modified = fileInfo.LastWriteTimeUtc;
                _mediaFileService.Update(trackFile);
                _logger.Debug($"Updated TrackFile metadata after embedding lyrics: Size={trackFile.Size}, Modified={trackFile.Modified:O}");
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Failed to update TrackFile metadata after embedding lyrics: {trackFile.Path}");
            }
        }

        private (string Content, string Extension)? CreateLyricsFile(Lyric lyric, TrackInfo trackInfo, LyricsEnhancerSettings settings)
        {
            Lyric lyricWithMeta = lyric with { Artist = trackInfo.Artist, Title = trackInfo.Title, Album = trackInfo.Album, Duration = trackInfo.DurationSeconds };

            (LyricConverterBase Converter, string Extension)? target = LyricsSyncLevel.Select(lyricWithMeta, (LyricOptions)settings.LrcFileOptions) switch
            {
                SyncLevel.WordSynced => LyricsHelper.ResolveWordSynced(settings),
                SyncLevel.LineSynced => LyricsHelper.ResolveLineSynced(settings),
                SyncLevel.Plain => LyricsHelper.ResolvePlainText(settings),
                _ => null
            };

            if (target == null)
                return null;

            string? content = target.Value.Converter.Write(lyricWithMeta);
            return string.IsNullOrEmpty(content) ? null : (content, target.Value.Extension);
        }
    }
}
