using NzbDrone.Core.Download;
using Tubifarry.Download.Clients.Soulseek.Models;
using Tubifarry.Indexers.Soulseek;

namespace Tubifarry.Download.Clients.Soulseek;

public static class SlskdStatusResolver
{
    public record DownloadStatus(
        DownloadItemStatus Status,
        string? Message,
        long TotalSize,
        long RemainingSize,
        TimeSpan? RemainingTime
    );

    public static DownloadStatus Resolve(SlskdDownloadItem item, TimeSpan? timeout, DateTime utcNow)
    {
        IReadOnlyList<SlskdDownloadFile> files = item.SlskdDownloadDirectory?.Files ?? [];

        long totalSize = 0, remainingSize = 0, totalSpeed = 0;
        bool anyActive = false, anyIncomplete = false, allIncompleteRemoteQueued = true;
        DateTime lastActivity = DateTime.MinValue;

        foreach (SlskdDownloadFile f in files)
        {
            totalSize += f.Size;
            remainingSize += f.BytesRemaining;

            DownloadItemStatus fs = SlskdFileState.GetStatus(f.State);
            if (fs == DownloadItemStatus.Completed)
                continue;

            anyIncomplete = true;

            if (fs == DownloadItemStatus.Downloading)
            {
                anyActive = true;
                totalSpeed += (long)f.AverageSpeed;
            }
            else if (fs == DownloadItemStatus.Queued)
            {
                bool remotelyQueued = Enum.TryParse(f.State, ignoreCase: true, out TransferStates queuedState)
                    && queuedState.HasFlag(TransferStates.Queued)
                    && queuedState.HasFlag(TransferStates.Remotely);

                if (!remotelyQueued)
                    anyActive = true;
            }

            DateTime requestedAt = ToUtc(f.RequestedAt);
            DateTime enqueuedAt = ToUtc(f.EnqueuedAt);
            DateTime startedAt = ToUtc(f.StartedAt);
            DateTime latest = Max(Max(requestedAt, enqueuedAt), Max(startedAt, startedAt + f.ElapsedTime));
            if (latest > lastActivity) lastActivity = latest;

            // All-stuck check: short-circuit once one file is NOT stuck
            if (allIncompleteRemoteQueued)
            {
                DateTime queuedSince = enqueuedAt != DateTime.MinValue ? enqueuedAt : requestedAt;
                bool stuckRemote = timeout.HasValue
                    && queuedSince != DateTime.MinValue
                    && Enum.TryParse<TransferStates>(f.State, ignoreCase: true, out TransferStates ts)
                    && ts.HasFlag(TransferStates.Queued)
                    && ts.HasFlag(TransferStates.Remotely)
                    && (utcNow - queuedSince) > timeout.Value;
                if (!stuckRemote)
                    allIncompleteRemoteQueued = false;
            }
        }

        HashSet<string> present = files.Select(f => f.Filename).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (SlskdFileData requested in item.FileData)
        {
            if (requested.Filename == null || present.Contains(requested.Filename) || IsCompleted(item, requested.Filename))
                continue;

            totalSize += requested.Size;
            remainingSize += requested.Size;
        }

        bool allStuckInRemoteQueue = anyIncomplete && allIncompleteRemoteQueued;

        bool isStaleTimedOut = !anyActive
            && anyIncomplete
            && timeout.HasValue
            && lastActivity != DateTime.MinValue
            && (utcNow - lastActivity) > timeout.Value * 2;

        int totalFileCount = 0, failedCount = 0, completedCount = 0;
        bool anyWarning = false, anyPaused = false, anyDownloadingState = false;
        List<string> failedFileNames = [];

        foreach (string filename in item.GetExpectedFilenames())
        {
            totalFileCount++;
            item.FileStates.TryGetValue(filename, out SlskdFileState? fs);
            string name = SlskdFolderNaming.GetFileName(filename);
            DownloadItemStatus s;
            if (item.EnqueueFailures.ContainsKey(filename))
            {
                s = DownloadItemStatus.Failed;
                name += " (not enqueued)";
            }
            else if (item.IsMissing(filename, utcNow))
            {
                s = DownloadItemStatus.Failed;
                name += " (no transfer in slskd)";
            }
            else
            {
                s = fs?.GetStatus() ?? DownloadItemStatus.Queued;
            }

            switch (s)
            {
                case DownloadItemStatus.Completed: completedCount++; break;
                case DownloadItemStatus.Failed:
                    failedCount++;
                    failedFileNames.Add(name);
                    break;
                case DownloadItemStatus.Warning: anyWarning = true; break;
                case DownloadItemStatus.Paused: anyPaused = true; break;
                case DownloadItemStatus.Downloading: anyDownloadingState = true; break;
            }
        }

        DownloadItemStatus status;
        string? message = null;

        if (allStuckInRemoteQueue && !anyActive)
        {
            status = DownloadItemStatus.Failed;
            message = "All files stuck in remote queue past timeout.";
        }
        else if (isStaleTimedOut)
        {
            status = DownloadItemStatus.Failed;
            message = "Download staled out with no progress past timeout.";
        }
        else if (totalFileCount > 0 && (double)failedCount / totalFileCount * 100 > 20)
        {
            status = DownloadItemStatus.Failed;
            message = $"Downloading {failedCount} files failed: {string.Join(", ", failedFileNames)}";
        }
        else if (failedCount != 0 && completedCount + failedCount == totalFileCount)
        {
            status = DownloadItemStatus.Failed;
            message = $"Downloading {failedCount} files failed: {string.Join(", ", failedFileNames)}";
        }
        else if (failedCount != 0)
        {
            status = DownloadItemStatus.Warning;
            message = $"Downloading {failedCount} files failed: {string.Join(", ", failedFileNames)}";
        }
        else if (anyWarning)
        {
            status = DownloadItemStatus.Warning;
            message = "Some files failed. Retrying download...";
        }
        else if (totalFileCount > 0 && completedCount == totalFileCount)
        {
            status = item.PostProcessPending || item.PostProcessTasks.Any(t => !t.IsCompleted)
                ? DownloadItemStatus.Downloading
                : item.PostProcessError != null ? DownloadItemStatus.Failed : DownloadItemStatus.Completed;
            message = item.PostProcessError;
        }
        else if (anyPaused)
        {
            status = DownloadItemStatus.Paused;
        }
        else if (anyDownloadingState)
        {
            status = DownloadItemStatus.Downloading;
        }
        else if (!anyActive && anyIncomplete)
        {
            status = DownloadItemStatus.Queued;
        }
        else
        {
            status = DownloadItemStatus.Queued;
        }

        TimeSpan? remainingTime = totalSpeed > 0
            ? TimeSpan.FromSeconds(remainingSize / (double)totalSpeed)
            : null;

        return new(status, message, totalSize, remainingSize, remainingTime);
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime ToUtc(DateTime value) => value == DateTime.MinValue ? value : value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value
    };

    private static bool IsCompleted(SlskdDownloadItem item, string filename) =>
        item.FileStates.TryGetValue(filename, out SlskdFileState? fileState) &&
        SlskdFileState.GetStatus(fileState.State) == DownloadItemStatus.Completed;
}
