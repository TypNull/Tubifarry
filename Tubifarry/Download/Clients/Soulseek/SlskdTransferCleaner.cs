using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients;
using NzbDrone.Core.RemotePathMappings;
using System.Collections.Concurrent;
using System.Net;
using Tubifarry.Download.Clients.Soulseek.Models;

namespace Tubifarry.Download.Clients.Soulseek;

public class SlskdTransferCleaner(ISlskdApiClient apiClient, SlskdLocalFiles localFiles, IRemotePathMappingService remotePathMappingService, IDiskProvider diskProvider, Logger logger)
{
    private readonly ISlskdApiClient _apiClient = apiClient;
    private readonly SlskdLocalFiles _localFiles = localFiles;
    private readonly IRemotePathMappingService _remotePathMappingService = remotePathMappingService;
    private readonly IDiskProvider _diskProvider = diskProvider;
    private const int CancelWaitAttempts = 10;
    private static readonly TimeSpan _cancelPollInterval = TimeSpan.FromSeconds(1);

    private readonly Logger _logger = logger;

    public async Task RemoveAsync(SlskdDownloadItem item, IReadOnlyCollection<SlskdDownloadItem> otherItems, SlskdProviderSettings settings)
    {
        await RemoveItemFilesAsync(item, otherItems, settings);

        if (settings.CleanStaleDirectories && !string.IsNullOrEmpty(item.SlskdDownloadDirectory?.Directory))
            await CleanStaleDirectoriesAsync(item, otherItems, settings);
    }

    private async Task RemoveItemFilesAsync(SlskdDownloadItem item, IReadOnlyCollection<SlskdDownloadItem> otherItems, SlskdProviderSettings settings)
    {
        List<SlskdDownloadFile> files = item.SlskdDownloadDirectory?.Files ?? [];
        if (files.Count == 0 || item.Username == null)
            return;

        try
        {
            await Task.WhenAll(item.PostProcessTasks.ToList());
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, $"Post-processing of {item.ID} failed before removal");
        }

        string username = item.Username;
        OsPath root = _localFiles.GetRoot(settings);
        ConcurrentBag<string> failures = [];

        await Task.WhenAll(files.Select(async file =>
        {
            bool completed = SlskdFileState.GetStatus(file.State) == DownloadItemStatus.Completed;
            try
            {
                if (await CancelAndRemoveAsync(settings, username, item, file))
                    _logger.Trace($"Removed transfer {file.Id}");
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Removing slskd transfer {file.Id} ({Path.GetFileName(file.Filename)}) failed");
                failures.Add(Path.GetFileName(file.Filename));
            }

            if (!completed || !item.IsOwnedFile(file.Filename))
                return;

            try
            {
                string? localFilePath = _localFiles.ResolveRecorded(item, root, file);

                if (localFilePath != null && !otherItems.Any(other => IsRecordedBy(other, root, localFilePath)))
                {
                    _diskProvider.DeleteFile(localFilePath);
                    _logger.Debug($"Deleted local file: {localFilePath}");
                }
                else
                {
                    _logger.Trace($"No local file recorded for this download, skipping deletion: {Path.GetFileName(file.Filename)}");
                }
            }
            catch (Exception ex)
            {
                _logger.Trace(ex, $"Could not access local file for {Path.GetFileName(file.Filename)}: {ex.Message}");
            }
        }));

        if (!failures.IsEmpty)
            throw new DownloadClientException($"Removing {failures.Count} slskd transfers of {item.ID} failed: {string.Join(", ", failures)}");
    }

    public async Task RemoveTransfersAsync(SlskdDownloadItem item, IReadOnlyCollection<SlskdDownloadFile> files, SlskdProviderSettings settings)
    {
        if (files.Count == 0 || item.Username == null)
            return;

        string username = item.Username;
        ConcurrentBag<string> failures = [];

        await Task.WhenAll(files.Select(async file =>
        {
            try
            {
                if (await CancelAndRemoveAsync(settings, username, item, file))
                    _logger.Debug($"Removed slskd transfer {file.Id} ({Path.GetFileName(file.Filename)}) started by a retry of {item.ID}");
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Removing slskd transfer {file.Id} ({Path.GetFileName(file.Filename)}) failed");
                failures.Add(Path.GetFileName(file.Filename));
            }
        }));

        if (!failures.IsEmpty)
            throw new DownloadClientException($"Removing {failures.Count} retried slskd transfers of {item.ID} failed: {string.Join(", ", failures)}");
    }

    private async Task<bool> CancelAndRemoveAsync(SlskdProviderSettings settings, string username, SlskdDownloadItem item, SlskdDownloadFile file)
    {
        if (!item.IsOwnedFile(file.Filename))
        {
            _logger.Debug($"Leaving slskd transfer {file.Id} ({Path.GetFileName(file.Filename)}) alone: it is not part of {item.ID}");
            return false;
        }

        if (SlskdFileState.GetStatus(file.State) != DownloadItemStatus.Completed)
        {
            await DeleteTransferAsync(settings, username, file.Id, false);
            await WaitForCompletionAsync(settings, username, file.Id);
            if (!item.IsOwnedFile(file.Filename))
                return false;
        }

        await DeleteTransferAsync(settings, username, file.Id, true);
        return true;
    }

    private async Task DeleteTransferAsync(SlskdProviderSettings settings, string username, string fileId, bool remove)
    {
        try
        {
            await _apiClient.DeleteTransferAsync(settings, username, fileId, remove);
        }
        catch (HttpException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.Trace($"Transfer {fileId} is already gone from slskd");
        }
    }

    private async Task WaitForCompletionAsync(SlskdProviderSettings settings, string username, string fileId)
    {
        for (int attempt = 0; attempt < CancelWaitAttempts; attempt++)
        {
            await Task.Delay(_cancelPollInterval);
            try
            {
                SlskdDownloadFile? transfer = await _apiClient.GetTransferAsync(settings, username, fileId);
                if (transfer == null || SlskdFileState.GetStatus(transfer.State) is DownloadItemStatus.Completed or DownloadItemStatus.Failed)
                    return;
            }
            catch (HttpException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }
        }
    }

    private static bool IsRecordedBy(SlskdDownloadItem other, OsPath root, string path) =>
        other.LocalFiles.Values.Any(relative =>
            SlskdFolderNaming.Combine(root, relative) is OsPath recorded &&
            string.Equals(SlskdLocalFiles.NormalizeFullPath(recorded.FullPath), SlskdLocalFiles.NormalizeFullPath(path), StringComparison.OrdinalIgnoreCase));

    private string GetLocalFolderPath(SlskdDownloadItem item, SlskdProviderSettings settings) =>
        _remotePathMappingService
            .RemapRemoteToLocal(settings.Host, item.GetFullFolderPath(new OsPath(settings.DownloadPath)))
            .FullPath;

    private async Task CleanStaleDirectoriesAsync(SlskdDownloadItem item, IReadOnlyCollection<SlskdDownloadItem> otherItems, SlskdProviderSettings settings)
    {
        string directoryPath = item.SlskdDownloadDirectory?.Directory ?? string.Empty;
        try
        {
            OsPath root = _localFiles.GetRoot(settings);
            string localPath = GetLocalFolderPath(item, settings);
            if (!SlskdLocalFiles.IsUnderRoot(localPath, root))
            {
                _logger.Debug($"Not cleaning {localPath}: it is not inside the download folder");
                return;
            }

            string normalized = SlskdLocalFiles.NormalizeFullPath(localPath);
            if (otherItems.Any(i => UsesFolder(i, normalized, settings)))
            {
                _logger.Debug($"Not cleaning {localPath}: other downloads still use it");
                return;
            }

            await Task.Delay(1000);

            List<SlskdUserTransfers> all = await _apiClient.GetAllTransfersAsync(settings);
            bool hasRemaining = all.SelectMany(u => u.Directories)
                .Any(d => d.Directory.Equals(directoryPath, StringComparison.OrdinalIgnoreCase));

            if (hasRemaining)
            {
                _logger.Trace($"Directory {directoryPath} still has active downloads: skipping cleanup");
                return;
            }

            if (_diskProvider.FolderExists(localPath))
            {
                int remaining = _diskProvider.GetFiles(localPath, true).Count();
                if (remaining > 0)
                {
                    _logger.Debug($"Not cleaning {localPath}: it still contains {remaining} files not proven to belong to {item.ID}");
                    return;
                }

                _logger.Debug($"Removing stale directory: {localPath}");
                _diskProvider.DeleteFolder(localPath, true);

                string? parent = Path.GetDirectoryName(normalized);

                if (!string.IsNullOrEmpty(parent)
                    && _diskProvider.FolderExists(parent)
                    && _diskProvider.FolderEmpty(parent)
                    && SlskdLocalFiles.IsUnderRoot(parent, root))
                {
                    _logger.Info($"Removing empty parent directory: {parent}");
                    _diskProvider.DeleteFolder(parent, false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, $"Error cleaning stale directories for path: {directoryPath}");
        }
    }

    private bool UsesFolder(SlskdDownloadItem other, string folder, SlskdProviderSettings settings)
    {
        try
        {
            string otherFolder = SlskdLocalFiles.NormalizeFullPath(GetLocalFolderPath(other, settings));
            return string.Equals(otherFolder, folder, StringComparison.OrdinalIgnoreCase) ||
                otherFolder.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return true;
        }
    }
}
