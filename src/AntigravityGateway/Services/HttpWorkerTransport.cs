using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AntigravityGateway.Models;
using AntigravityGateway.Options;

namespace AntigravityGateway.Services;

public interface IWorkerTransport
{
    IAsyncEnumerable<AgyStreamEvent> StreamAsync(
        AgyWorkerOptions worker,
        AgyRunRequest request,
        int timeoutSeconds,
        CancellationToken ct);

    Task<bool> CheckHealthAsync(AgyWorkerOptions worker, CancellationToken ct);
    Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(AgyWorkerOptions worker, CancellationToken ct);
    Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(AgyWorkerOptions worker, int limit, CancellationToken ct);
    Task<bool> DeleteConversationAsync(AgyWorkerOptions worker, string conversationId, CancellationToken ct);
    Task<GeneratedImageData?> GetGeneratedImageAsync(
        AgyWorkerOptions worker,
        string? responseText,
        string? conversationId,
        CancellationToken ct);
    Task<AgyWorkerQuotaSnapshot> GetQuotaAsync(
        AgyWorkerOptions worker,
        bool forceRefresh,
        CancellationToken ct) =>
        Task.FromResult(AgyQuotaParser.Unavailable(worker.Id, DateTimeOffset.UtcNow, "Quota query not implemented by transport."));
}

public sealed class HttpWorkerTransport : IWorkerTransport
{
    public const string HttpClientName = "AgyWorker";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HttpWorkerTransport> _logger;

    public HttpWorkerTransport(IHttpClientFactory httpClientFactory, ILogger<HttpWorkerTransport> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async IAsyncEnumerable<AgyStreamEvent> StreamAsync(
        AgyWorkerOptions worker,
        AgyRunRequest request,
        int timeoutSeconds,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var url = $"{worker.BaseUrl}/internal/stream";

        var payload = new
        {
            prompt = request.Prompt,
            model = request.Model,
            conversationId = request.ConversationId,
            jsonSchema = request.JsonSchema,
            timeoutSeconds,
            leanAgent = request.UseLeanAgent,
            images = request.Images?.Select(i => new { mimeType = i.MimeType, base64Data = i.Base64Data }).ToList()
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };
        AttachSecret(httpReq, worker);

        HttpResponseMessage? response = null;
        string? transportError = null;
        try
        {
            response = await client.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            transportError = $"Worker HTTP error ({worker.Id}): request timed out or was canceled.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Worker '{WorkerId}' unreachable at {BaseUrl}: {Message}", worker.Id, worker.BaseUrl, ex.Message);
            transportError = $"Worker HTTP error ({worker.Id}): {ex.Message}";
        }

        if (transportError is not null || response is null)
        {
            yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: transportError ?? $"Worker HTTP error ({worker.Id}).", WorkerId: worker.Id);
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var statusCode = (int)response.StatusCode;
                var errMsg = string.IsNullOrWhiteSpace(body)
                    ? $"Worker HTTP error ({worker.Id}): HTTP {statusCode}."
                    : $"Worker HTTP error ({worker.Id}): HTTP {statusCode} - {body.Trim()}";
                yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: errMsg, WorkerId: worker.Id);
                yield break;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (true)
            {
                string? line = null;
                string? readError = null;
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    readError = $"Worker HTTP error ({worker.Id}): stream timed out or was canceled.";
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Stream interrupted from worker '{WorkerId}'.", worker.Id);
                    readError = $"Worker HTTP error ({worker.Id}): stream interrupted ({ex.Message})";
                }

                if (readError is not null)
                {
                    yield return new AgyStreamEvent(AgyEventType.Error, ErrorMessage: readError, WorkerId: worker.Id);
                    yield break;
                }

                if (line is null)
                {
                    break;
                }

                var evt = AgyStreamParser.ParseLine(line);
                if (evt is null)
                {
                    continue;
                }

                yield return evt with { WorkerId = worker.Id };
            }
        }
    }

    public async Task<bool> CheckHealthAsync(AgyWorkerOptions worker, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{worker.BaseUrl}/internal/health");
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return false;

            var data = await resp.Content.ReadFromJsonAsync<WorkerHealthPayload>(JsonOptions, timeoutCts.Token);
            return data?.Ok == true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<AgyModelDescriptor>> ListModelsAsync(AgyWorkerOptions worker, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{worker.BaseUrl}/internal/models");
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return [];

            var data = await resp.Content.ReadFromJsonAsync<WorkerModelsPayload>(JsonOptions, timeoutCts.Token);
            return data?.Models?.Select(m => new AgyModelDescriptor(m.Id, m.DisplayName)).ToList() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not list models from worker '{WorkerId}'.", worker.Id);
            return [];
        }
    }

    public async Task<IReadOnlyList<AgyConversationSummary>> ListConversationsAsync(AgyWorkerOptions worker, int limit, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{worker.BaseUrl}/internal/conversations?limit={Math.Clamp(limit, 0, 200)}");
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return [];

            var data = await resp.Content.ReadFromJsonAsync<WorkerConversationsPayload>(JsonOptions, timeoutCts.Token);
            return data?.Conversations?
                .Select(c => new AgyConversationSummary(c.Id, c.Size, c.Modified, c.Status, c.Title, worker.Id))
                .ToList() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Skipping conversation list from unreachable worker '{WorkerId}': {Message}", worker.Id, ex.Message);
            return [];
        }
    }

    public async Task<bool> DeleteConversationAsync(AgyWorkerOptions worker, string conversationId, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{worker.BaseUrl}/internal/conversations/{Uri.EscapeDataString(conversationId.Trim())}");
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete conversation {ConversationId} on worker '{WorkerId}'.", conversationId, worker.Id);
            return false;
        }
    }

    public async Task<GeneratedImageData?> GetGeneratedImageAsync(
        AgyWorkerOptions worker,
        string? responseText,
        string? conversationId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var extractedPath = LocalWorkerTransport.ExtractImagePathFromResponse(responseText);
            var url = $"{worker.BaseUrl}/internal/conversations/{Uri.EscapeDataString(conversationId.Trim())}/image";
            if (!string.IsNullOrWhiteSpace(extractedPath))
            {
                url += $"?path={Uri.EscapeDataString(extractedPath)}";
            }

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            var mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var ext = mediaType switch
            {
                "image/jpeg" => ".jpg",
                "image/webp" => ".webp",
                _ => ".png"
            };

            return new GeneratedImageData(bytes, ext);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch generated image for conversation {ConversationId} from worker '{WorkerId}'.", conversationId, worker.Id);
            return null;
        }
    }

    public async Task<AgyWorkerQuotaSnapshot> GetQuotaAsync(AgyWorkerOptions worker, bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var client = _httpClientFactory.CreateClient(HttpClientName);
            var url = forceRefresh
                ? $"{worker.BaseUrl}/internal/usage?refresh=true"
                : $"{worker.BaseUrl}/internal/usage";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AttachSecret(req, worker);

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var err = string.IsNullOrWhiteSpace(body)
                    ? $"Worker returned HTTP {(int)resp.StatusCode} from /internal/usage."
                    : $"HTTP {(int)resp.StatusCode}: {body.Trim()}";
                return AgyQuotaParser.Unavailable(worker.Id, now, err);
            }

            return AgyQuotaParser.Parse(worker.Id, body, now);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch quota from worker '{WorkerId}' at {BaseUrl}.", worker.Id, worker.BaseUrl);
            return AgyQuotaParser.Unavailable(worker.Id, now, ex.Message);
        }
    }

    private static void AttachSecret(HttpRequestMessage request, AgyWorkerOptions worker)
    {
        if (!string.IsNullOrWhiteSpace(worker.ApiSecret))
        {
            request.Headers.TryAddWithoutValidation("X-Worker-Secret", worker.ApiSecret);
        }
    }

    private sealed record WorkerHealthPayload(bool Ok, int ActiveRequests, string? AgyVersion);
    private sealed record WorkerModelDto(string Id, string DisplayName);
    private sealed record WorkerModelsPayload(List<WorkerModelDto>? Models);
    private sealed record WorkerConversationDto(string Id, string Size, string Modified, string Status, string Title);
    private sealed record WorkerConversationsPayload(List<WorkerConversationDto>? Conversations);
}
