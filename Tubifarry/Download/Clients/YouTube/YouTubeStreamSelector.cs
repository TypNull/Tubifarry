using YouTubeMusicAPI.Models.Streaming;

namespace Tubifarry.Download.Clients.YouTube
{
    public static class YouTubeStreamSelector
    {
        private const double QualityCap = 99.5;

        private static readonly Dictionary<string, (double A, double B, int Preference)> QualityCurves = new(StringComparer.OrdinalIgnoreCase)
        {
            ["opus"] = (204.69449, 0.032838175776, 3),
            ["mp4a.40.2"] = (100.0, 0.019761666509, 2),
            ["mp4a.40.5"] = (100.0, 0.019035012127, 1)
        };

        public static AudioStreamInfo? Select(IEnumerable<AudioStreamInfo> streams, PreferredStreamFormat preferred = PreferredStreamFormat.HighestQuality)
        {
            List<AudioStreamInfo> ranked = [.. streams
                .OrderBy(IsDynamicRangeCompressed)
                .ThenByDescending(QualityBand)
                .ThenByDescending(CodecPreference)
                .ThenByDescending(AverageKbps)
                .ThenBy(s => s.Itag)];

            AudioStreamInfo? best = ranked.FirstOrDefault();
            Func<AudioStreamInfo, bool>? matches = preferred switch
            {
                PreferredStreamFormat.Opus => IsOpus,
                PreferredStreamFormat.AAC => IsAac,
                _ => null
            };
            if (best == null || matches == null)
                return best;
            bool bestIsCompressed = IsDynamicRangeCompressed(best);
            return ranked.FirstOrDefault(s => IsDynamicRangeCompressed(s) == bestIsCompressed && matches(s)) ?? best;
        }

        public static double EstimateQuality(AudioStreamInfo stream)
        {
            double kbps = AverageKbps(stream);
            if (kbps <= 0 || stream.Container?.Codecs is not string codec || !QualityCurves.TryGetValue(codec, out (double A, double B, int Preference) curve))
                return -1;
            return Math.Clamp(100 - (curve.A * Math.Exp(-curve.B * kbps)), 0, QualityCap);
        }

        public static double AverageKbps(AudioStreamInfo stream)
        {
            bool known = stream.ContentLenght > 0 && stream.ContentLenght != long.MaxValue && stream.Duration > TimeSpan.Zero && stream.Duration != TimeSpan.MaxValue;
            return known
                ? stream.ContentLenght * 8d / stream.Duration.TotalSeconds / 1000d
                : Math.Max(stream.Bitrate, 0) / 1000d;
        }

        public static bool IsOpus(AudioStreamInfo stream) =>
            string.Equals(stream.Container?.Codecs, "opus", StringComparison.OrdinalIgnoreCase);

        public static bool IsAac(AudioStreamInfo stream) =>
            stream.Container?.Codecs?.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) == true;

        public static bool IsDynamicRangeCompressed(AudioStreamInfo stream) =>
            stream.Url?.Contains("drc%3D1", StringComparison.OrdinalIgnoreCase) == true || stream.Url?.Contains("drc=1", StringComparison.OrdinalIgnoreCase) == true;

        public static string GetExtension(AudioStreamInfo stream) =>
            string.Equals(stream.Container?.Format, "webm", StringComparison.OrdinalIgnoreCase) ? ".webm" : ".m4a";

        private static int QualityBand(AudioStreamInfo stream) => (int)Math.Floor(EstimateQuality(stream));

        private static int CodecPreference(AudioStreamInfo stream) =>
            stream.Container?.Codecs is string codec && QualityCurves.TryGetValue(codec, out (double A, double B, int Preference) curve) ? curve.Preference : 0;
    }
}
