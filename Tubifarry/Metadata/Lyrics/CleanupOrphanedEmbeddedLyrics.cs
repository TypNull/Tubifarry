using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Housekeeping;

namespace Tubifarry.Metadata.Lyrics
{
    public class CleanupOrphanedEmbeddedLyrics : IHousekeepingTask
    {
        private readonly IMainDatabase _database;

        public CleanupOrphanedEmbeddedLyrics(IMainDatabase database) => _database = database;

        public void Clean()
        {
            using System.Data.IDbConnection mapper = _database.OpenConnection();
            mapper.Execute(@"DELETE FROM ""LyricFiles""
                             WHERE ""Id"" IN (
                             SELECT ""LyricFiles"".""Id"" FROM ""LyricFiles""
                             LEFT OUTER JOIN ""TrackFiles""
                             ON ""LyricFiles"".""TrackFileId"" = ""TrackFiles"".""Id""
                             WHERE ""LyricFiles"".""ArtistId"" = 0
                             AND ""TrackFiles"".""Id"" IS NULL)");
        }
    }
}
