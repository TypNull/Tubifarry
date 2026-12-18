using FluentValidation.Results;
using System.Text.Json;
using Tubifarry.Download.Clients.Soulseek.Models;
using Tubifarry.Indexers.Soulseek;

namespace Tubifarry.Download.Clients.Soulseek;

public class SlskdUserTransfers
{
    public string Username { get; set; } = string.Empty;
    public IEnumerable<SlskdDownloadDirectory> Directories { get; set; } = [];
}

public class SlskdEventRecord
{
    public Guid Id { get; set; }
    public DateTime Timestamp { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Data { get; set; } = string.Empty;
}

public record SlskdBatch(string? Destination);

public record SlskdOptions(SlskdDestinationConfig? Destination, int DownloadRetryAttempts)
{
    public bool RetriesDownloads => DownloadRetryAttempts > 1;

    public static SlskdOptions FromOptions(JsonElement options)
    {
        int attempts = options.TryGetProperty("transfers", out JsonElement transfers) && transfers.ValueKind == JsonValueKind.Object &&
            transfers.TryGetProperty("download", out JsonElement download) && download.ValueKind == JsonValueKind.Object &&
            download.TryGetProperty("retry", out JsonElement retry) && retry.ValueKind == JsonValueKind.Object &&
            retry.TryGetProperty("attempts", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed)
                ? parsed
                : 0;

        return new SlskdOptions(SlskdDestinationConfig.FromOptions(options), attempts);
    }
}

public interface ISlskdApiClient
{
    Task<SlskdEnqueueResult> EnqueueDownloadAsync(SlskdProviderSettings settings, string username, IEnumerable<(string Filename, long Size)> files, string? externalId = null, string? destination = null);
    Task<List<SlskdUserTransfers>> GetAllTransfersAsync(SlskdProviderSettings settings, bool includeRemoved = false);
    Task<SlskdUserTransfers?> GetUserTransfersAsync(SlskdProviderSettings settings, string username);
    Task<SlskdBatch?> GetBatchAsync(SlskdProviderSettings settings, string batchId);
    Task<SlskdDownloadFile?> GetTransferAsync(SlskdProviderSettings settings, string username, string fileId);
    Task<int?> GetQueuePositionAsync(SlskdProviderSettings settings, string username, string fileId);
    Task DeleteTransferAsync(SlskdProviderSettings settings, string username, string fileId, bool remove = false);
    Task DeleteAllCompletedAsync(SlskdProviderSettings settings);
    Task<string?> GetDownloadPathAsync(SlskdProviderSettings settings);
    Task<SlskdDestinationConfig?> GetDestinationConfigAsync(SlskdProviderSettings settings);
    Task<SlskdOptions?> GetOptionsAsync(SlskdProviderSettings settings);
    Task<ValidationFailure?> TestConnectionAsync(SlskdProviderSettings settings);
    Task<SlskdHealthState> GetHealthAsync(SlskdProviderSettings settings);
    Task EnsureDestinationAsync(SlskdProviderSettings settings);
    Task<(List<SlskdEventRecord> Events, int TotalCount)> GetEventsAsync(SlskdProviderSettings settings, int offset, int limit);
}
