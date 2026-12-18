using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.Extras.Metadata.Files;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;

namespace Tubifarry.Metadata.Lyrics
{
    public class LyricsUpgrader
    {
        private const int SqlBatchSize = 500;
        private static readonly TimeSpan DelayBetweenTracks = TimeSpan.FromMilliseconds(250);

        private readonly TrackFileRepositoryHelper _trackFileRepositoryHelper;
        private readonly ILyricFileService _lyricFileService;
        private readonly IDiskProvider _diskProvider;
        private readonly IRecycleBinProvider _recycleBinProvider;
        private readonly Logger _logger;

        public LyricsUpgrader(
            TrackFileRepositoryHelper trackFileRepositoryHelper,
            ILyricFileService lyricFileService,
            IDiskProvider diskProvider,
            IRecycleBinProvider recycleBinProvider,
            Logger logger)
        {
            _trackFileRepositoryHelper = trackFileRepositoryHelper;
            _lyricFileService = lyricFileService;
            _diskProvider = diskProvider;
            _recycleBinProvider = recycleBinProvider;
            _logger = logger;
        }

        public LyricsUpdateResult UpgradeAll(LyricsEnhancerSettings settings, Func<Artist, TrackFile, MetadataFileResult?> fetch)
        {
            LyricsUpdateResult result = new();
            if (LyricsSyncLevel.Preferred((LyricOptions)settings.LrcFileOptions) <= SyncLevel.Plain)
                return result;

            List<TrackFile> batch = _trackFileRepositoryHelper.GetTracksWithLrcFilesBatch(0, SqlBatchSize);

            while (batch.Count > 0)
            {
                foreach (TrackFile trackFile in batch.Where(x => NeedsUpgrade(x, settings)))
                {
                    result.Checked++;
                    if (TryUpgrade(trackFile, fetch))
                        result.Upgraded++;
                    Thread.Sleep(DelayBetweenTracks);
                }

                batch = _trackFileRepositoryHelper.GetTracksWithLrcFilesBatch(batch.Max(x => x.Id), SqlBatchSize);
            }

            return result;
        }

        private bool NeedsUpgrade(TrackFile trackFile, LyricsEnhancerSettings settings)
        {
            try
            {
                if (trackFile.Artist?.Value == null || !LyricsSyncLevel.IsUpgradeCheckDue(_lyricFileService.GetFilesByTrackFile(trackFile.Id), settings.UpdateInterval))
                    return false;

                SyncLevel existing = LyricsSyncLevel.OfExistingFiles(trackFile.Path, _diskProvider);
                return existing != SyncLevel.None && existing < LyricsSyncLevel.Preferred((LyricOptions)settings.LrcFileOptions);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Error checking lyrics for track: {trackFile.Path}");
                return false;
            }
        }

        private bool TryUpgrade(TrackFile trackFile, Func<Artist, TrackFile, MetadataFileResult?> fetch)
        {
            try
            {
                Artist artist = trackFile.Artist.Value;
                MetadataFileResult? lyrics = fetch(artist, trackFile);

                if (lyrics == null || !IsBetter(lyrics, trackFile))
                {
                    MarkChecked(trackFile);
                    return false;
                }

                ReplaceLyrics(artist, trackFile, lyrics);
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Error upgrading lyrics for track: {trackFile.Path}");
                return false;
            }
        }

        private bool IsBetter(MetadataFileResult lyrics, TrackFile trackFile) =>
            LyricsSyncLevel.Of(lyrics.Contents, Path.GetExtension(lyrics.RelativePath)) > LyricsSyncLevel.OfExistingFiles(trackFile.Path, _diskProvider);

        private void MarkChecked(TrackFile trackFile) =>
            _lyricFileService.Upsert(_lyricFileService.GetFilesByTrackFile(trackFile.Id));

        private void ReplaceLyrics(Artist artist, TrackFile trackFile, MetadataFileResult lyrics)
        {
            List<LyricFile> replaced = _lyricFileService.GetFilesByTrackFile(trackFile.Id);
            string lyricsPath = Path.Combine(artist.Path, lyrics.RelativePath);

            _diskProvider.WriteAllText(lyricsPath, lyrics.Contents);
            _lyricFileService.DeleteMany(replaced.Select(x => x.Id));
            _trackFileRepositoryHelper.CreateAndUpsertLyricFile(artist, trackFile, lyrics.RelativePath);

            foreach (string path in replaced.Select(x => Path.Combine(artist.Path, x.RelativePath)).Where(x => x.PathNotEquals(lyricsPath)))
                RecycleFile(artist, path);

            _logger.Debug($"Upgraded lyrics: {lyrics.RelativePath}");
        }

        private void RecycleFile(Artist artist, string path)
        {
            if (!_diskProvider.FileExists(path))
                return;

            string subfolder = _diskProvider.GetParentFolder(artist.Path).GetRelativePath(_diskProvider.GetParentFolder(path));
            _recycleBinProvider.DeleteFile(path, subfolder);
        }
    }
}
