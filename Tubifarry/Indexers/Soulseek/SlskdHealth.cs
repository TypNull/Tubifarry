using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Indexers.Exceptions;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace Tubifarry.Indexers.Soulseek;

public record SlskdHealthState(bool Ready, string Message);

public class SlskdUnavailableException(string message) : IndexerException(null!, message);

public static class SlskdHealth
{
    private static readonly TimeSpan _cacheLifetime = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<string, (SlskdHealthState State, DateTime CheckedAt)> _states = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, bool> _lastReady = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _transitionLock = new();
    private static readonly Logger _logger = NzbDroneLogger.GetLogger(typeof(SlskdHealth));

    public static async Task<SlskdHealthState> GetAsync(IHttpClient httpClient, string baseUrl, string? apiKey)
    {
        string key = baseUrl.TrimEnd('/');
        if (_states.TryGetValue(key, out (SlskdHealthState State, DateTime CheckedAt) cached) && DateTime.UtcNow - cached.CheckedAt < _cacheLifetime)
            return cached.State;

        SlskdHealthState state = await FetchAsync(httpClient, key, apiKey);
        _states[key] = (state, DateTime.UtcNow);
        ReportTransition(key, state);
        return state;
    }

    public static bool IsTransportFailure(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpException http when http.Response == null || http.Response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout:
                case WebException:
                case HttpRequestException:
                case System.Net.Sockets.SocketException:
                case IOException:
                case TimeoutException:
                case OperationCanceledException:
                    return true;
            }
        }

        return false;
    }

    public static void Invalidate(string baseUrl) => _states.TryRemove(baseUrl.TrimEnd('/'), out _);

    public static bool IsLoggedIn(JsonElement server)
    {
        if (server.ValueKind != JsonValueKind.Object)
            return false;

        if (server.TryGetProperty("isConnected", out JsonElement connected) && connected.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            server.TryGetProperty("isLoggedIn", out JsonElement loggedIn) && loggedIn.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return connected.GetBoolean() && loggedIn.GetBoolean();

        string state = GetState(server);
        return state.Contains("Connected", StringComparison.OrdinalIgnoreCase) && state.Contains("LoggedIn", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetState(JsonElement server) =>
        server.ValueKind == JsonValueKind.Object && server.TryGetProperty("state", out JsonElement state) && state.ValueKind == JsonValueKind.String
            ? state.GetString() ?? string.Empty
            : string.Empty;

    private static async Task<SlskdHealthState> FetchAsync(IHttpClient httpClient, string baseUrl, string? apiKey)
    {
        try
        {
            HttpRequestBuilder builder = new HttpRequestBuilder($"{baseUrl}/api/v0/application")
                .SetHeader("Accept", "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                builder.SetHeader("X-API-KEY", apiKey);

            HttpRequest request = builder.Build();
            request.AllowAutoRedirect = true;
            request.SuppressHttpError = true;
            request.RequestTimeout = TimeSpan.FromSeconds(15);
            HttpResponse response = await httpClient.ExecuteAsync(request);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new SlskdHealthState(false, $"Slskd at {baseUrl} rejected the API key.");

            if (response.StatusCode != HttpStatusCode.OK)
                return new SlskdHealthState(false, $"Slskd at {baseUrl} is unavailable. Status: {response.StatusCode}");

            using JsonDocument doc = JsonDocument.Parse(response.Content);
            JsonElement server = doc.RootElement.TryGetProperty("server", out JsonElement serverEl) ? serverEl : default;

            if (!IsLoggedIn(server))
            {
                string state = GetState(server);
                return new SlskdHealthState(false, $"Slskd at {baseUrl} is not logged in to the Soulseek server (state: {(state.Length > 0 ? state : "unknown")}).");
            }

            return new SlskdHealthState(true, $"Slskd at {baseUrl} is connected and logged in.");
        }
        catch (Exception ex)
        {
            return new SlskdHealthState(false, $"Slskd at {baseUrl} is unreachable: {ex.Message}");
        }
    }

    private static void ReportTransition(string key, SlskdHealthState state)
    {
        lock (_transitionLock)
        {
            bool known = _lastReady.TryGetValue(key, out bool wasReady);
            _lastReady[key] = state.Ready;

            if (!state.Ready && (!known || wasReady))
                _logger.Warn(state.Message);
            else if (state.Ready && known && !wasReady)
                _logger.Info(state.Message);
        }
    }
}
