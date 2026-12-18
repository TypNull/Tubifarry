using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Download;
using NzbDrone.Core.Parser.Model;
using System.Collections.Concurrent;
using System.Text.Json;
using Tubifarry.Indexers.Soulseek;

namespace Tubifarry.Download.Clients.Soulseek.Models;

public class SlskdDownloadItem
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan _missingGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan PostProcessWait = TimeSpan.FromMinutes(2);
    private readonly Logger _logger;
    private readonly object _enqueueFailuresLock = new();
    private readonly object _retryLock = new();
    private int _enqueueFailuresVersion;
    private int _persistedEnqueueFailuresVersion;

    public string ID { get; set; }
    public List<SlskdFileData> FileData { get; set; } = [];
    public string? Username { get; set; }
    public ReleaseInfo ReleaseInfo { get; set; }

    public event EventHandler<SlskdFileState>? FileStateChanged;

    private SlskdDownloadDirectory? _slskdDownloadDirectory;
    private readonly Dictionary<string, SlskdFileState> _previousFileStates = [];

    public List<Task> PostProcessTasks { get; } = [];
    public ConcurrentBag<Task> RetryTasks { get; } = [];
    public ConcurrentDictionary<string, string> PendingRetryTransfers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, byte> RetryBatchIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, byte> RetryTransferIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Removing { get; private set; }
    public DownloadItemStatus? LastReportedStatus { get; set; }
    public string? ConfirmedSubdirectory { get; set; }
    public bool ConfirmedByDirectoryEvent { get; set; }
    public string? DerivedSubdirectory { get; set; }
    public string? EnqueueDestination { get; set; }
    public string? BatchId { get; set; }
    public DateTime GrabbedAt { get; set; }
    public ConcurrentDictionary<string, string> LocalFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MovedLocalFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> EnqueueFailures { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsOwnedFile(string? filename) => filename != null && !EnqueueFailures.ContainsKey(filename);
    public ConcurrentDictionary<string, DateTime> MissingSince { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool DiscMergeScheduled { get; set; }
    public bool FolderRenameScheduled { get; set; }
    public bool FolderProcessingDisabled { get; set; }
    public DateTime? PostProcessDeferredSince { get; set; }
    public bool PostProcessPending => PostProcessDeferredSince is DateTime since && !FolderProcessingDisabled && DateTime.UtcNow - since < PostProcessWait;
    public string? PostProcessError { get; set; }
    public IReadOnlyDictionary<string, SlskdFileState> FileStates => _previousFileStates;

    public SlskdDownloadDirectory? SlskdDownloadDirectory
    {
        get => _slskdDownloadDirectory;
        set
        {
            if (_slskdDownloadDirectory == value)
                return;
            CompareFileStates(value);
            _slskdDownloadDirectory = value;
        }
    }

    public SlskdDownloadItem(ReleaseInfo releaseInfo)
    {
        _logger = NzbDroneLogger.GetLogger(this);
        ReleaseInfo = releaseInfo;
        FileData = JsonSerializer.Deserialize<List<SlskdFileData>>(ReleaseInfo.Source, _jsonOptions) ?? [];
        ID = GetStableMD5Id(FileData.Select(file => file.Filename));
        _logger.Trace($"Created SlskdDownloadItem with ID: {ID}");
    }

    public static string GetUserScopedId(string username, IEnumerable<string?> filenames) =>
        GetStableMD5Id(filenames.Select(filename => $"{username}|{filename}"));

    public static string GetStableMD5Id(IEnumerable<string?> filenames)
    {
        string combined = string.Join("|", filenames.Order());
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(combined);
        return BitConverter.ToString(System.Security.Cryptography.MD5.HashData(bytes)).Replace("-", "").ToLowerInvariant();
    }

    public void AddEnqueueFailure(string filename, string message)
    {
        lock (_enqueueFailuresLock)
        {
            EnqueueFailures[filename] = message;
            _enqueueFailuresVersion++;
        }
    }

    public bool TryGetUnpersistedEnqueueFailures(out Dictionary<string, string> failures, out int version)
    {
        lock (_enqueueFailuresLock)
        {
            version = _enqueueFailuresVersion;
            failures = new Dictionary<string, string>(EnqueueFailures, StringComparer.OrdinalIgnoreCase);
            return version != _persistedEnqueueFailuresVersion;
        }
    }

    public void MarkEnqueueFailuresPersisted(int version)
    {
        lock (_enqueueFailuresLock)
            _persistedEnqueueFailuresVersion = Math.Max(_persistedEnqueueFailuresVersion, version);
    }

    public bool TryStartRetry(Func<Task> start)
    {
        lock (_retryLock)
        {
            if (Removing)
                return false;

            RetryTasks.Add(start());
            return true;
        }
    }

    public Task[] BeginRemoval()
    {
        lock (_retryLock)
        {
            Removing = true;
            return RetryTasks.ToArray();
        }
    }

    public void CancelRemoval()
    {
        lock (_retryLock)
            Removing = false;
    }

    public void RecordRetryTransfers(IEnumerable<SlskdDownloadFile> files)
    {
        foreach (SlskdDownloadFile file in files)
        {
            bool inRetryBatch = file.BatchId != null && RetryBatchIds.ContainsKey(file.BatchId);
            bool replacesRetried = PendingRetryTransfers.TryGetValue(file.Filename, out string? previousId) && !string.Equals(previousId, file.Id, StringComparison.OrdinalIgnoreCase);
            if (!inRetryBatch && !replacesRetried)
                continue;

            RetryTransferIds.TryAdd(file.Id, 0);
            PendingRetryTransfers.TryRemove(file.Filename, out _);
        }
    }

    public bool IsRetryTransfer(SlskdDownloadFile file) =>
        RetryTransferIds.ContainsKey(file.Id) || (file.BatchId != null && RetryBatchIds.ContainsKey(file.BatchId));

    public List<string> GetExpectedFilenames() =>
        FileData.Select(f => f.Filename).OfType<string>().Concat(FileStates.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public void UpdateMissingFiles(IEnumerable<SlskdDownloadFile>? observed, DateTime utcNow)
    {
        HashSet<string> present = (observed ?? []).Select(f => f.Filename).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string filename in GetExpectedFilenames())
        {
            bool completed = FileStates.TryGetValue(filename, out SlskdFileState? fileState) &&
                SlskdFileState.GetStatus(fileState.State) == DownloadItemStatus.Completed;

            if (present.Contains(filename) || completed)
                MissingSince.TryRemove(filename, out _);
            else
                MissingSince.TryAdd(filename, utcNow);
        }
    }

    public bool IsMissing(string filename, DateTime utcNow) =>
        MissingSince.TryGetValue(filename, out DateTime since) && utcNow - since >= _missingGrace;

    public static string GetUsername(string downloadUrl) => Uri.UnescapeDataString(downloadUrl.TrimEnd('/').Split('/')[^1]);

    private void CompareFileStates(SlskdDownloadDirectory? newDirectory)
    {
        if (newDirectory?.Files == null)
            return;

        IEnumerable<SlskdDownloadFile> latestFiles = newDirectory.Files
            .GroupBy(f => f.Filename, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(f => f.RequestedAt).First());

        foreach (SlskdDownloadFile file in latestFiles)
        {
            if (_previousFileStates.TryGetValue(file.Filename, out SlskdFileState? fileState) && fileState != null)
            {
                fileState.UpdateFile(file);
                if (fileState.State != fileState.PreviousState)
                {
                    _logger.Trace($"State change: {Path.GetFileName(file.Filename)} | {fileState.PreviousState} -> {fileState.State}");
                    FileStateChanged?.Invoke(this, fileState);
                }
            }
            else
            {
                SlskdFileState newFileState = new(file);
                _previousFileStates.Add(file.Filename, newFileState);

                DownloadItemStatus initialStatus = SlskdFileState.GetStatus(file.State);
                if (initialStatus == DownloadItemStatus.Failed)
                {
                    _logger.Trace($"Initial state is failed: {Path.GetFileName(file.Filename)} | {file.State}");
                    FileStateChanged?.Invoke(this, newFileState);
                }
            }
        }
    }

    public OsPath GetFullFolderPath(OsPath downloadPath)
    {
        string? subdirectory = ConfirmedSubdirectory ?? DerivedSubdirectory;
        if (subdirectory?.Length == 0)
            return downloadPath;

        string leaf = SlskdDownloadDirectory?.Directory is string directory ? SlskdFolderNaming.GetLeaf(directory) : string.Empty;
        return SlskdFolderNaming.Combine(downloadPath, subdirectory)
            ?? SlskdFolderNaming.Combine(downloadPath, leaf.Length > 0 ? leaf : null)
            ?? downloadPath + new OsPath(ID);
    }
}
