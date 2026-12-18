namespace Tubifarry.Metadata.Lyrics
{
    public class LyricsUpdateResult
    {
        public int Created { get; set; }
        public int Upgraded { get; set; }
        public int Checked { get; set; }
        public int Synced { get; set; }
        public int Failed { get; set; }

        public void Add(LyricsUpdateResult other)
        {
            Created += other.Created;
            Upgraded += other.Upgraded;
            Checked += other.Checked;
            Synced += other.Synced;
            Failed += other.Failed;
        }
    }
}
