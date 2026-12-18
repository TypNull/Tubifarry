using NzbDrone.Common.Disk;
using NzbDrone.Core.Download;
using NzbDrone.Core.RemotePathMappings;
using Tubifarry.Download.Clients.Soulseek.Models;

namespace Tubifarry.Download.Clients.Soulseek;

public class SlskdLocalFiles(IRemotePathMappingService remotePathMappingService, IDiskProvider diskProvider)
{
    private readonly IRemotePathMappingService _remotePathMappingService = remotePathMappingService;
    private readonly IDiskProvider _diskProvider = diskProvider;

    public OsPath GetRoot(SlskdProviderSettings settings) =>
        _remotePathMappingService.RemapRemoteToLocal(settings.Host, new OsPath(settings.DownloadPath));

    public static string NormalizeFullPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool IsUnderRoot(string path, OsPath root) =>
        NormalizeFullPath(path).StartsWith(NormalizeFullPath(root.FullPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static void Record(SlskdDownloadItem item, SlskdProviderSettings settings, string remoteFilename, string localFilename)
    {
        if (SlskdPathResolver.MakeRelativeToDownloads(settings.DownloadPath, localFilename) is not { Length: > 0 } relative)
            return;

        lock (item.MovedLocalFiles)
        {
            if (!item.MovedLocalFiles.Contains(remoteFilename))
                item.LocalFiles[remoteFilename] = relative;
        }
    }

    public static void RecordMove(SlskdDownloadItem item, string remoteFilename, string relative)
    {
        lock (item.MovedLocalFiles)
        {
            item.MovedLocalFiles.Add(remoteFilename);
            item.LocalFiles[remoteFilename] = relative;
        }
    }

    public string? ResolveRecorded(SlskdDownloadItem item, OsPath root, SlskdDownloadFile file) =>
        item.LocalFiles.TryGetValue(file.Filename, out string? relative) &&
        SlskdFolderNaming.Combine(root, relative) is OsPath recorded &&
        IsUnderRoot(recorded.FullPath, root) &&
        _diskProvider.FileExists(recorded.FullPath)
            ? recorded.FullPath
            : null;

    public static IEnumerable<SlskdDownloadFile> GetCompletedFiles(SlskdDownloadItem item) =>
        item.FileStates.Values
            .Where(fs => fs.GetStatus() == DownloadItemStatus.Completed)
            .Select(fs => fs.File);

    public bool HasSize(string path, long size, bool allowUnknownSize)
    {
        if (size <= 0)
            return allowUnknownSize;

        try
        {
            return _diskProvider.GetFileSize(path) == size;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
