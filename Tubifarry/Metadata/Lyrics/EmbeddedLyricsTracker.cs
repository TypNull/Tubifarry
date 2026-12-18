using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;

namespace Tubifarry.Metadata.Lyrics
{
    public class EmbeddedLyricsTracker
    {
        private readonly ILyricFileService _lyricFileService;

        public EmbeddedLyricsTracker(ILyricFileService lyricFileService) => _lyricFileService = lyricFileService;

        public bool IsCheckDue(TrackFile trackFile, int intervalDays)
        {
            List<LyricFile> entries = GetEntries(trackFile);
            return entries.Count == 0 || LyricsSyncLevel.IsUpgradeCheckDue(entries, intervalDays);
        }

        public void MarkChecked(TrackFile trackFile)
        {
            List<LyricFile> entries = GetEntries(trackFile);
            if (entries.Count == 0)
                entries.Add(CreateEntry(trackFile));

            _lyricFileService.Upsert(entries);
        }

        public void Reset(TrackFile trackFile) =>
            _lyricFileService.DeleteMany(GetEntries(trackFile).Select(x => x.Id));

        private List<LyricFile> GetEntries(TrackFile trackFile) =>
            _lyricFileService.GetFilesByTrackFile(trackFile.Id).Where(x => x.RelativePath.Length == 0).ToList();

        private static LyricFile CreateEntry(TrackFile trackFile) => new()
        {
            ArtistId = 0,
            TrackFileId = trackFile.Id,
            AlbumId = trackFile.AlbumId,
            RelativePath = string.Empty,
            Extension = string.Empty
        };
    }
}
