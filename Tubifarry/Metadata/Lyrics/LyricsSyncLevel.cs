using NzbDrone.Common.Disk;
using NzbDrone.Core.Extras.Lyrics;
using Tubifarry.Core.Records;
using Tubifarry.Metadata.Lyrics.Converters;

namespace Tubifarry.Metadata.Lyrics
{
    public enum SyncLevel
    {
        None = 0,
        Plain = 1,
        LineSynced = 2,
        WordSynced = 3
    }

    public static class LyricsSyncLevel
    {
        private static readonly TimeSpan MaximumUpgradeDelay = TimeSpan.FromDays(90);
        private static readonly TimeSpan ScheduleTolerance = TimeSpan.FromDays(1);

        public static SyncLevel Of(Lyric lyric) =>
            lyric.HasWordSync ? SyncLevel.WordSynced :
            lyric.HasLineSync ? SyncLevel.LineSynced :
            SyncLevel.Plain;

        public static SyncLevel Of(string? content, string extension)
        {
            if (string.IsNullOrWhiteSpace(content))
                return SyncLevel.None;

            LyricConverterBase converter = extension.ToLowerInvariant() switch
            {
                LyricsHelper.TtmlExtension => new TtmlConverter(),
                LyricsHelper.LyricsfileExtension => new LyricsfileConverter(),
                _ => new ElrcConverter()
            };

            return converter.Read(content) is Lyric lyric ? Of(lyric) : SyncLevel.Plain;
        }

        public static SyncLevel OfExistingFiles(string trackFilePath, IDiskProvider diskProvider) =>
            LyricFileExtensions.Extensions
                .Select(extension => Path.ChangeExtension(trackFilePath, extension))
                .Where(diskProvider.FileExists)
                .Select(path => Of(diskProvider.ReadAllText(path), Path.GetExtension(path)))
                .DefaultIfEmpty(SyncLevel.None)
                .Max();

        public static SyncLevel Preferred(LyricOptions option) => option switch
        {
            LyricOptions.OnlyWordSynced or LyricOptions.PreferWordSynced => SyncLevel.WordSynced,
            LyricOptions.OnlyLineSynced or LyricOptions.PreferLineSynced => SyncLevel.LineSynced,
            LyricOptions.OnlyPlain => SyncLevel.Plain,
            _ => SyncLevel.None
        };

        public static SyncLevel Preferred(LyricsEnhancerSettings settings)
        {
            SyncLevel fileLevel = Preferred((LyricOptions)settings.LrcFileOptions);
            SyncLevel embedLevel = Preferred((LyricOptions)settings.LyricEmbeddingOption);
            return fileLevel > embedLevel ? fileLevel : embedLevel;
        }

        public static SyncLevel? Select(Lyric lyric, LyricOptions option) => option switch
        {
            LyricOptions.OnlyPlain => SyncLevel.Plain,
            LyricOptions.OnlyLineSynced when lyric.HasLineSync => SyncLevel.LineSynced,
            LyricOptions.PreferLineSynced => lyric.HasLineSync ? SyncLevel.LineSynced : SyncLevel.Plain,
            LyricOptions.OnlyWordSynced when lyric.HasWordSync => SyncLevel.WordSynced,
            LyricOptions.PreferWordSynced => Of(lyric),
            _ => null
        };

        public static bool IsUpgradeCheckDue(List<LyricFile> files, int intervalDays)
        {
            LyricFile? file = files.MaxBy(x => x.LastUpdated);
            if (file == null)
                return false;

            TimeSpan delay = file.LastUpdated - file.Added;
            if (delay > MaximumUpgradeDelay)
                delay = MaximumUpgradeDelay;

            TimeSpan interval = TimeSpan.FromDays(intervalDays);
            if (delay < interval)
                delay = interval;

            return DateTime.UtcNow - file.LastUpdated >= delay - ScheduleTolerance;
        }
    }
}
