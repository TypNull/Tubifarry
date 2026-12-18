using NLog;
using NzbDrone.Core.Download;
using Tubifarry.Core.Telemetry;
using Tubifarry.Download.Clients.Soulseek.Models;
using Tubifarry.Indexers.Soulseek;

namespace Tubifarry.Download.Clients.Soulseek;

public class SlskdRetryHandler(ISlskdApiClient apiClient, ISentryHelper sentry, Logger logger)
{
    private const int MaxFailedSubmissions = 3;
    private static readonly TimeSpan _submissionRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _nativeRetryWindow = TimeSpan.FromMinutes(2);

    private readonly ISlskdApiClient _apiClient = apiClient;
    private readonly ISentryHelper _sentry = sentry;
    private readonly Logger _logger = logger;

    public void OnFileStateChanged(SlskdDownloadItem? item, SlskdFileState fileState, SlskdProviderSettings settings, bool nativeRetries)
    {
        TransferStates state = ParseState(fileState.State);
        bool ownedByNativeRetry = nativeRetries && IsNativelyRetried(state);

        if (!ownedByNativeRetry)
            fileState.NativeRetryUntil = DateTime.MinValue;
        else if (!state.HasFlag(TransferStates.Completed))
            fileState.NativeRetryUntil = DateTime.MaxValue;
        else if (fileState.NativeRetryUntil == DateTime.MaxValue || SlskdFileState.GetStatus(fileState.PreviousState) != DownloadItemStatus.Failed)
            fileState.NativeRetryUntil = DateTime.UtcNow + _nativeRetryWindow;

        int limit = GetRetryLimit(fileState, state, settings, ownedByNativeRetry);
        fileState.UpdateMaxRetryCount(limit);

        if (item != null
            && limit > 0
            && fileState.GetStatus() == DownloadItemStatus.Failed
            && fileState.RetryCount >= fileState.MaxRetryCount)
        {
            bool allOthersCompleted = item.FileStates.Values
                .Where(fs => !ReferenceEquals(fs, fileState))
                .All(fs => fs.GetStatus() == DownloadItemStatus.Completed);

            if (allOthersCompleted)
                fileState.UpdateMaxRetryCount(fileState.MaxRetryCount + 2);
        }

        if (item == null || ownedByNativeRetry || fileState.GetStatus() != DownloadItemStatus.Warning)
            return;

        _logger.Trace($"Retry triggered: {Path.GetFileName(fileState.File.Filename)} | State: {fileState.State} | Attempt: {fileState.RetryCount + 1}/{fileState.MaxRetryCount}");
        if (!item.TryStartRetry(() => RetryDownloadAsync(item, fileState, settings)))
            fileState.DeferRetry(TimeSpan.Zero);
    }

    public void RetryDeferred(IEnumerable<SlskdDownloadItem> items, SlskdProviderSettings settings)
    {
        DateTime now = DateTime.UtcNow;
        foreach (SlskdDownloadItem item in items.Where(i => !i.Removing))
        {
            foreach (SlskdFileState fileState in item.FileStates.Values.Where(fs => fs.RetryDeferred && fs.RetryNotBefore <= now).ToList())
            {
                fileState.RetryDeferred = false;
                if (fileState.GetStatus() != DownloadItemStatus.Warning)
                    continue;

                _logger.Trace($"Deferred retry triggered: {Path.GetFileName(fileState.File.Filename)} | State: {fileState.State} | Attempt: {fileState.RetryCount + 1}/{fileState.MaxRetryCount}");
                if (!item.TryStartRetry(() => RetryDownloadAsync(item, fileState, settings)))
                    fileState.DeferRetry(TimeSpan.Zero);
            }
        }
    }

    private static int GetRetryLimit(SlskdFileState fileState, TransferStates state, SlskdProviderSettings settings, bool ownedByNativeRetry)
    {
        if (fileState.RetriesExhausted)
            return fileState.RetryCount;

        if (settings.RetryAttempts <= 0 || ownedByNativeRetry || state.HasFlag(TransferStates.Cancelled))
            return 0;

        return settings.RetryAttempts;
    }

    private static bool IsNativelyRetried(TransferStates state) =>
        state.HasFlag(TransferStates.Errored) || state.HasFlag(TransferStates.TimedOut);

    private static TransferStates ParseState(string state) =>
        Enum.TryParse(state, ignoreCase: true, out TransferStates parsed) ? parsed : TransferStates.None;

    private async Task RetryDownloadAsync(SlskdDownloadItem item, SlskdFileState fileState, SlskdProviderSettings settings)
    {
        SlskdHealthState health = await _apiClient.GetHealthAsync(settings);
        if (item.Removing)
        {
            fileState.DeferRetry(TimeSpan.Zero);
            return;
        }

        if (!health.Ready)
        {
            fileState.DeferRetry(TimeSpan.Zero);
            _logger.Debug($"Retry of {Path.GetFileName(fileState.File.Filename)} deferred: {health.Message}");
            return;
        }

        ISpan? span = _sentry.StartSpan("slskd.retry", Path.GetFileName(fileState.File.Filename));
        _sentry.SetSpanData(span, "file.name", Path.GetFileName(fileState.File.Filename));
        _sentry.SetSpanData(span, "retry.attempt", fileState.RetryCount + 1);

        bool accepted = false;
        SlskdEnqueueFailure? rejection = null;
        try
        {
            SlskdFileData? fileData = item.FileData.FirstOrDefault(f => f.Filename == fileState.File.Filename);
            if (fileData == null)
            {
                fileState.RecordFailedSubmission(0, TimeSpan.Zero);
                _sentry.FinishSpan(span, SpanStatus.NotFound);
                return;
            }

            string username = item.Username ?? SlskdDownloadItem.GetUsername(item.ReleaseInfo.DownloadUrl);

            SlskdEnqueueResult result = await _apiClient.EnqueueDownloadAsync(settings, username, [(fileState.File.Filename, fileData.Size)], externalId: item.ID, destination: item.EnqueueDestination);
            accepted = result.Enqueued.Count > 0;
            rejection = accepted ? null : result.Failed.FirstOrDefault(f => string.Equals(f.Filename, fileState.File.Filename, StringComparison.OrdinalIgnoreCase)) ?? result.Failed.FirstOrDefault();

            if (accepted)
            {
                if (result.BatchId != null)
                    item.RetryBatchIds.TryAdd(result.BatchId, 0);
                else
                    item.PendingRetryTransfers[fileState.File.Filename] = fileState.File.Id;
                _logger.Trace($"Retry enqueued: {Path.GetFileName(fileState.File.Filename)}");
                _sentry.FinishSpan(span, SpanStatus.Ok);
            }
            else
            {
                _logger.Warn($"Retry of {Path.GetFileName(fileState.File.Filename)} was not accepted by slskd: {string.Join("; ", result.Failed.Select(f => f.Message).Distinct())}");
                _sentry.FinishSpan(span, SpanStatus.Aborted);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, $"Failed to retry download for file: {fileState.File.Filename}");
            _sentry.FinishSpan(span, ex);
        }

        if (accepted)
        {
            fileState.IncrementAttempt();
        }
        else if (rejection != null)
        {
            item.AddEnqueueFailure(fileState.File.Filename, rejection.Message);
            fileState.RecordFailedSubmission(0, TimeSpan.Zero);
        }
        else
        {
            fileState.RecordFailedSubmission(MaxFailedSubmissions, _submissionRetryDelay);
        }
    }
}
