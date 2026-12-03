using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using TastileDesktop.Models;

namespace TastileDesktop.Services;

public record ApiResult<T>(T? Data, HttpStatusCode? StatusCode, bool IsSuccess);

public class CoreApiClient
{
    private readonly HttpClient _httpClient;
    private readonly HttpClient? _eventClient;
    private readonly Func<Task<string?>>? _getAccessToken;
    private readonly Func<Task<TastileDesktop.Models.AuthSession?>>? _refreshTokens;
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "tastile-desktop-debug.log");
    private static readonly SemaphoreSlim _refreshLock = new(1, 1);

    /// <summary>
    /// Upper bound for one command send including the response body read.
    /// `HttpClient.Timeout` only covers until response headers arrive, so a
    /// stalled body would otherwise hang the outbox flush gate forever
    /// (desktop#105). Command endpoints legitimately take >10s under load
    /// (core#671), so this is deliberately more generous than the read
    /// timeout while still bounded.
    /// </summary>
    private static readonly TimeSpan CommandSendTimeout = TimeSpan.FromSeconds(60);

    public static string DebugLogPath => LogPath;

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            Debug.WriteLine(message);
        }
        catch
        {
        }
    }

    public CoreApiClient(
        string? baseUrl = null,
        Func<Task<string?>>? getAccessToken = null,
        Func<Task<TastileDesktop.Models.AuthSession?>>? refreshTokens = null)
    {
        var resolvedBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? AppSettings.ApiBaseUrl
            : baseUrl;
        _getAccessToken = getAccessToken;
        _refreshTokens = refreshTokens;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(resolvedBaseUrl),
            Timeout = TimeSpan.FromSeconds(10),
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("TastileDesktop/0.3");
        // Separate client for SSE with infinite timeout (request/response endpoints use the 10s timeout).
        _eventClient = new HttpClient
        {
            BaseAddress = _httpClient.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _eventClient.DefaultRequestHeaders.UserAgent.ParseAdd("TastileDesktop/0.3");
    }

    internal CoreApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        if (_httpClient.Timeout == TimeSpan.FromSeconds(100))
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(10);
        }
        _eventClient = httpClient;
    }

    internal CoreApiClient(
        HttpClient httpClient,
        Func<Task<string?>>? getAccessToken,
        Func<Task<TastileDesktop.Models.AuthSession?>>? refreshTokens = null)
        : this(httpClient)
    {
        _getAccessToken = getAccessToken;
        _refreshTokens = refreshTokens;
    }

    /// <summary>
    /// Sends a request with an attached Bearer token (if a provider is configured).
    /// On 401, asks the configured refresh hook to validate the BetterAuth
    /// session against <c>GET /api/auth/session</c> and retries the request
    /// once with the (re-validated) BetterAuth session token. The refresh
    /// hook returns <c>null</c> when the session is genuinely dead — in that
    /// case we surface 401 to the caller so the UI can re-prompt for sign-in.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithAuthAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        var initialToken = _getAccessToken is not null ? await _getAccessToken() : null;
        if (!string.IsNullOrEmpty(initialToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", initialToken);
        }

        var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized || _refreshTokens is null)
        {
            return response;
        }

        // 401 → serialize refresh attempts so a single in-flight session
        // validation is shared across concurrent callers. The refresh hook
        // (BetterAuthAuthService.RefreshAsync) round-trips the session token
        // against /api/auth/session and clears the local session on a hard
        // 401, so a dead token cannot loop forever.
        response.Dispose();
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check: another request may have refreshed already
            var currentToken = _getAccessToken is not null ? await _getAccessToken() : null;
            if (!string.IsNullOrEmpty(currentToken) && currentToken != initialToken)
            {
                // Token was refreshed by another request, retry with it
                var retry = new HttpRequestMessage(request.Method, request.RequestUri);
                if (request.Content is not null) retry.Content = request.Content;
                retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", currentToken);
                return await client.SendAsync(retry, cancellationToken);
            }

            var refreshed = await _refreshTokens();
            if (refreshed is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("token refresh failed"),
                };
            }

            var retryWithRefresh = new HttpRequestMessage(request.Method, request.RequestUri);
            if (request.Content is not null) retryWithRefresh.Content = request.Content;
            retryWithRefresh.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshed.SessionToken);
            return await client.SendAsync(retryWithRefresh, cancellationToken);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task AttachBearerAsync(HttpRequestMessage request)
    {
        if (_getAccessToken is null)
        {
            return;
        }

        try
        {
            var token = await _getAccessToken();
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }
        catch (Exception ex)
        {
            Log($"token-provider failed: {ex.Message}");
        }
    }

    private static NotSupportedException NotSupportedOnV1(string operation)
        => new($"Operation '{operation}' has no v1 API equivalent and is not supported by the desktop v1 client.");

    // Wraps a typed payload in the v1 CommandEnvelope per v1/14 §1.
    // Every POST/DELETE that maps to a v1 CommandKind handler requires
    // this envelope; only `idempotency_key` is mandatory, the rest is
    // sent as null when the caller has nothing to assert.
    private static CommandEnvelope<TPayload> WrapEnvelope<TPayload>(TPayload payload)
        => new(
            ExpectedRevision: null,
            IdempotencyKey: Guid.NewGuid(),
            OccurredAt: null,
            Payload: payload);

    private async Task<ApiResult<T>> GetJsonWithStatusAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[GetJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={body}");
            return new ApiResult<T>(default, response.StatusCode, false);
        }
        var data = await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
        return new ApiResult<T>(data, response.StatusCode, true);
    }

    /// <summary>
    /// Fetches `GET /v1/source-tiles/{id}` as raw JSON for the §17
    /// `definition` read-back merge used by source-tile editing
    /// (NF04-D04). Returns null on transport failure or non-2xx.
    /// </summary>
    public async Task<JsonElement?> GetSourceTileDetailAsync(string sourceTileId, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/source-tiles/{sourceTileId}");
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[GetSourceTileDetailAsync] /v1/source-tiles/{sourceTileId} => {(int)response.StatusCode} {response.StatusCode} body={body}");
            return null;
        }
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Read-only reflow dry-run (`POST /v1/source-tiles/{id}/reflow/preview`,
    /// v1/14 §17, desktop#80). The endpoint runs the apply code path inside
    /// a rolled-back transaction, so it is a direct API call — never an
    /// outbox command. Returns the transport result; callers parse
    /// `aggregate_meta` via `SourceReflowResultParser`.
    /// </summary>
    public async Task<CommandTransportResult> PreviewSourceTileReflowAsync(
        string sourceTileId,
        long expectedRevision,
        object payload,
        CancellationToken cancellationToken = default)
    {
        var envelope = SyncCommandEnvelope.Create(
            payload,
            Guid.NewGuid().ToString(),
            DateTimeOffset.UtcNow.ToString("O"),
            expectedRevision);
        return await SendCommandAsync(
            "POST",
            $"/v1/source-tiles/{sourceTileId}/reflow/preview",
            envelope.ToEnvelopeJson(),
            cancellationToken);
    }

    private async Task<T?> GetJsonAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[GetJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={body}");
            return default;
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
    }

    private async Task<TResponse?> PostJsonAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body),
        };
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var bodyText = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[PostJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={bodyText}");
        }
        return await ReadCommandResponseAsync<TResponse>(response, cancellationToken);
    }

    private async Task<TResponse?> PostJsonAsync<TResponse>(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[PostJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={body}");
        }
        return await ReadCommandResponseAsync<TResponse>(response, cancellationToken);
    }

    private async Task<TResponse?> DeleteJsonAsync<TResponse>(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[DeleteJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={body}");
        }
        return await ReadCommandResponseAsync<TResponse>(response, cancellationToken);
    }

    // DELETE-with-body variant.  v1 archive_tile requires a
    // CommandEnvelope<ArchiveTilePayload> body; axum tolerates a
    // request body on DELETE.
    private async Task<TResponse?> DeleteJsonAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, path)
        {
            Content = JsonContent.Create(body),
        };
        using var response = await SendWithAuthAsync(_httpClient, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var bodyText = await response.Content.ReadAsStringAsync(cancellationToken);
            Log($"[DeleteJsonAsync] {path} => {(int)response.StatusCode} {response.StatusCode} body={bodyText}");
        }
        return await ReadCommandResponseAsync<TResponse>(response, cancellationToken);
    }

    private static async Task<TResponse?> ReadCommandResponseAsync<TResponse>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // Command endpoints often return Ok=false with a populated `Prompt`
        // payload (e.g. create_conflict) on 4xx, so we attempt to parse the
        // body for any 2xx/4xx response and only treat 5xx + transport
        // failures as "no response".
        if ((int)response.StatusCode >= 500)
        {
            return default;
        }

        return await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: cancellationToken);
    }

    // Health
    public async Task<bool> CheckHealthAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/health");
            using var response = await SendWithAuthAsync(_httpClient, request);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // Read endpoints (v1)
    public Task<V1TileListResponse?> GetTilesAsync()
        => GetJsonAsync<V1TileListResponse>("/v1/tiles");

    public Task<V1TileListResponse?> GetTilesAsync(string viewMode, string? lifecycle = null, int? limit = null, string? search = null, string? cursor = null)
    {
        // v1 list_tiles only honors `owner_ids`, `limit`, and `cursor`.
        // `viewMode`, `lifecycle`, and `search` are v0-only filters and are
        // ignored on the v1 endpoint; callers that still pass them get the
        // default owner-scoped page and must classify/filter client-side
        // (desktop#103).
        var queryParams = new List<string>();
        if (limit.HasValue) queryParams.Add($"limit={limit.Value}");
        if (!string.IsNullOrEmpty(cursor)) queryParams.Add($"cursor={Uri.EscapeDataString(cursor)}");
        var query = queryParams.Count > 0 ? "?" + string.Join("&", queryParams) : string.Empty;
        return GetJsonAsync<V1TileListResponse>($"/v1/tiles{query}");
    }

    public Task<ExecutionView?> GetExecutionViewAsync()
        => throw NotSupportedOnV1("GetExecutionViewAsync (no execution_id)");

    public Task<TileView?> GetTileByIdAsync(string tileId)
        => GetJsonAsync<TileView>($"/v1/tiles/{tileId}");

    public Task<EditableTileView?> GetEditableTileByIdAsync(string tileId)
        => GetJsonAsync<EditableTileView>($"/v1/tiles/{tileId}/editable");

    public Task<TilesInProgressResponse?> GetTilesInProgressAsync()
        => throw NotSupportedOnV1("GetTilesInProgressAsync");

    public Task<ActiveTileResponse?> GetActiveTileAsync()
        => GetJsonAsync<ActiveTileResponse>("/v1/active-tile");

    public Task<ExecutionResponse?> GetExecutionAsync()
        => throw NotSupportedOnV1("GetExecutionAsync (no execution_id)");

    public Task<PendingPromptResponse?> GetPendingPromptAsync()
        => GetJsonAsync<PendingPromptResponse>("/v1/prompts/pending");

    public async Task<TimelineTodayResponse?> GetTodayTimelineAsync()
    {
        // v1/14 read model: /v1/timeline/today returns a flat array of
        // TimelineItemRead objects, not a wrapped { items } envelope.
        var items = await GetJsonAsync<List<CoreTimelineItemResponse>>("/v1/timeline/today");
        return items is null
            ? null
            : new TimelineTodayResponse(Items: items.Select(MapTimelineItem).ToList());
    }

    public async Task<TimelineTodayResponse?> GetTimelineForViewportAsync(TimelineViewportSettings viewport)
    {
        var request = CalendarViewportResolver.Resolve(viewport, DateTimeOffset.Now.ToLocalTime());
        var anchor = Uri.EscapeDataString(request.AnchorLocal.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        var tzOffset = (int)request.AnchorLocal.Offset.TotalSeconds;
        // /v1/calendar/{day,week,month,year} all return the same flat
        // TimelineItemRead array covering the resolved window (core
        // forward_timeline → get_timeline). There is no projection object
        // with blocks/all_day_spans in the v1 contract (desktop#92).
        var items = await GetJsonAsync<List<CoreTimelineItemResponse>>(
            $"{request.ViewPath}?anchor={anchor}&tz_offset={tzOffset}");
        if (items is null)
        {
            return null;
        }

        return new TimelineTodayResponse(
            Items: items
                .OrderBy(item => item.Span?.Start, StringComparer.Ordinal)
                .Select(MapTimelineItem)
                .ToList(),
            RangeStart: null,
            RangeEnd: null);
    }

    private static TimelineItemView MapTimelineItem(CoreTimelineItemResponse item)
    {
        var isLabel = item.Role == 1;
        var resolutionState = item.Resolution?.State ?? 0;
        var kind = isLabel
            ? "label"
            : resolutionState switch
            {
                2 => "blocked",
                1 => "closed",
                _ => "scheduled",
            };
        var start = item.Span?.Start;
        var end = item.Span?.End;
        return new TimelineItemView(
            Kind: kind,
            TileId: item.TileId,
            SemanticRole: isLabel ? "label" : null,
            Title: item.Content?.Title ?? string.Empty,
            StartedAt: start ?? string.Empty,
            EndedAt: end,
            DurationMin: ResolveDurationMinutes(start, end),
            IsActive: false);
    }

    // Sync API v2 (v1/14 §6, core#558/#559). Status-carrying variants so
    // the caller can distinguish HTTP 410 CURSOR_EXPIRED (resnapshot) from
    // transient failures. `cursor` is the opaque server token — never
    // decoded or constructed client-side.
    public Task<ApiResult<SyncSnapshotResponse>> GetSyncSnapshotPageWithStatusAsync(
        string? cursor, int limit = 1000, CancellationToken cancellationToken = default)
    {
        var query = $"?limit={limit}";
        if (!string.IsNullOrEmpty(cursor))
        {
            query += $"&cursor={Uri.EscapeDataString(cursor)}";
        }
        return GetJsonWithStatusAsync<SyncSnapshotResponse>($"/v1/sync/snapshot{query}", cancellationToken);
    }

    public Task<ApiResult<SyncResponse>> GetSyncDeltaWithStatusAsync(
        string? cursor, int limit = 1000, CancellationToken cancellationToken = default)
    {
        var query = $"?limit={limit}";
        if (!string.IsNullOrEmpty(cursor))
        {
            query += $"&cursor={Uri.EscapeDataString(cursor)}";
        }
        return GetJsonWithStatusAsync<SyncResponse>($"/v1/sync{query}", cancellationToken);
    }

    /// <summary>
    /// Sends a raw command envelope to a v1 command endpoint and returns
    /// the transport-level result (status + body) for the offline command
    /// outbox (NF04-D06). The body is sent verbatim — callers build the
    /// `CommandEnvelope` JSON themselves so the persisted outbox row and
    /// the wire payload can never diverge.
    /// </summary>
    public async Task<CommandTransportResult> SendCommandAsync(
        string httpMethod, string path, string envelopeJson, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), path)
        {
            Content = new StringContent(envelopeJson, System.Text.Encoding.UTF8, "application/json"),
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CommandSendTimeout);
        try
        {
            using var response = await SendWithAuthAsync(_httpClient, request, timeoutCts.Token);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            return new CommandTransportResult((int)response.StatusCode, body, response.IsSuccessStatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Send timeout, not caller cancellation: report as a retryable
            // transport failure so the outbox records the attempt and
            // halts the pass instead of faulting the whole flush.
            return new CommandTransportResult(0, "command send timed out", false);
        }
    }

    /// <summary>
    /// Opens the SSE change-notification stream `GET /v1/sync/stream`
    /// (v1/14 §6-6, core#559). Notification-only: `change` events carry
    /// `{entityKind, entityId, changeKind}` plus the sync cursor as the
    /// SSE `id` — never entity state. The caller pulls `GET /v1/sync`
    /// for state. `lastEventId` resumes replay after that sync cursor.
    /// The returned response must be disposed by the caller; the body is
    /// a live `text/event-stream`.
    /// </summary>
    public async Task<HttpResponseMessage> OpenSyncStreamAsync(
        string? lastEventId, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/sync/stream");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (!string.IsNullOrEmpty(lastEventId))
        {
            // Last-Event-ID carries a sync cursor verbatim (v1/14 §6-6).
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        // The event client has an infinite timeout for long-lived streams.
        return await SendWithAuthAsync(_eventClient ?? _httpClient, request, cancellationToken);
    }

    public IAsyncEnumerable<string> StreamStateEventsAsync(CancellationToken cancellationToken = default)
    {
        // v1 has no equivalent SSE state stream; the previous /read/events/state
        // endpoint was a v0 daemon surface that has been removed. Fail loudly
        // so any SSE caller surfaces the regression.
        throw NotSupportedOnV1("StreamStateEventsAsync");
    }

    // Returns raw JSON because Event uses serde tagged enum
    public async Task<JsonElement?> GetEventsRawAsync()
    {
        try
        {
            var json = await _httpClient.GetStringAsync("/v1/debug/events");
            return JsonDocument.Parse(json).RootElement;
        }
        catch
        {
            return null;
        }
    }

    // Command endpoints (v1)
    //
    // The v1 server validates every `POST /v1/...` command against
    // a `CommandRequest<TPayload>` envelope (idempotency_key +
    // expected_revision + payload).  Only the payload field is
    // call-shape-specific; the surrounding envelope is generated by
    // `WrapEnvelope`.  Where the existing desktop DTO cannot produce
    // a safe v1 payload (the v0 fields don't line up with v1's typed
    // payloads), the method throws `NotSupportedException` so the
    // regression is explicit.

    public Task<CommandResponse?> CreateTileAsync(string title, string? nextAction = null, string? doneDefinition = null)
        => throw NotSupportedOnV1(
            "CreateTileAsync: v1 CreateTilePayload requires typed TileKind + PlanRole (i16) and the desktop form's free-text fields don't map. " +
            "Use a CreateTileRequest whose UI collects v1-shaped fields before re-introducing this call.");

    public Task<CommandResponse?> CreateTileAsync(CreateTileRequest request)
        => throw NotSupportedOnV1(
            "CreateTileAsync(CreateTileRequest): v1 CreateTilePayload requires typed TileKind + PlanRole (i16); the existing free-form CreateTileRequest carries v0-shaped fields. " +
            "A v1-shaped DTO must be introduced at the UI boundary first.");

    public Task<CommandResponse?> StartTileAsync(string tileId)
        => throw NotSupportedOnV1(
            $"StartTileAsync: v1 StartTilePayload requires plan_id + PlacementSource + PlacementSourceRef + PlacementBaseline; a tile_id alone cannot satisfy '{tileId}'.");

    public Task<CommandResponse?> CompleteTileAsync(string? tileId = null, string? nextTileId = null, string? scope = null)
        => throw NotSupportedOnV1(
            "CompleteTileAsync: v1 SetTileLifecyclePayload (the handler behind /complete) requires a numeric state (0=active,1=deferred,2=completed); the desktop's (tile_id, next_tile_id, scope) free-form shape doesn't map. " +
            "Introduce a v1 lifecycle DTO at the UI boundary.");

    public Task<CommandResponse?> DeferTileAsync(string tileId, string? reason = null, int? minutes = null)
        => throw NotSupportedOnV1(
            $"DeferTileAsync: v1 SetTileLifecyclePayload requires a numeric state (1=deferred) and a deferred_until timestamp; the desktop's (reason, minutes) shape doesn't map for tile '{tileId}'.");

    public Task<CommandResponse?> StartBreakAsync(int breakMin, string? insertionMode = null)
        => throw NotSupportedOnV1("StartBreakAsync (breaks are not modeled in v1)");

    public Task<CommandResponse?> EndBreakAsync()
        => throw NotSupportedOnV1("EndBreakAsync (breaks are not modeled in v1)");

    public Task<CommandResponse?> AttachMemoAsync(string? tileId, string text, string? memoKind = null)
    {
        if (string.IsNullOrEmpty(tileId))
        {
            throw NotSupportedOnV1("AttachMemoAsync requires a tile_id on v1");
        }
        if (memoKind is not null)
        {
            // v1 AttachMemoPayload has no memo_kind field; raising
            // here prevents silently dropping the kind from the wire.
            throw NotSupportedOnV1(
                $"AttachMemoAsync: v1 AttachMemoPayload has no 'memo_kind' field (provided '{memoKind}'). Drop memo_kind or extend the v1 payload type.");
        }
        var envelope = WrapEnvelope(new AttachMemoV1Payload(TileId: tileId!, Body: text));
        return PostJsonAsync<CommandEnvelope<AttachMemoV1Payload>, CommandResponse>(
            $"/v1/tiles/{tileId}/memos", envelope);
    }

    public Task<CommandResponse?> ExtendTileAsync(int extendMin)
        => throw NotSupportedOnV1("ExtendTileAsync (no tile_id parameter and no v1 extend endpoint in this scope)");

    // DeleteTileAsync → archive_tile.  v1 archive_tile accepts a
    // CommandEnvelope<ArchiveTilePayload> body ({ tile_id }).
    public Task<CommandResponse?> DeleteTileAsync(string tileId)
    {
        var envelope = WrapEnvelope(new ArchiveTileV1Payload(TileId: tileId));
        return DeleteJsonAsync<CommandEnvelope<ArchiveTileV1Payload>, CommandResponse>(
            $"/v1/tiles/{tileId}", envelope);
    }

    public Task<CommandResponse?> UpdateTileAsync(string tileId, CreateTileRequest request)
        => throw NotSupportedOnV1(
            $"UpdateTileAsync: v1 UpdateTilePayload uses (title, description, color, icon, external_id) — the desktop's CreateTileRequest carries v0-shaped fields (next_action, done_definition, temporal, objective, ...). tile_id='{tileId}'.");

    public Task<RequestPromptResponse?> RequestPromptAsync(string tileId)
        => throw NotSupportedOnV1(
            $"RequestPromptAsync: v1 create_prompt expects a free-form {{ kind, payload }} envelope, not a tile-only body (tile_id='{tileId}'). " +
            "Introduce a v1-shaped prompt request DTO before re-introducing this call.");

    // startup-recovery is intentionally free-form on the server (the
    // handler accepts raw serde_json::Value) so we do NOT wrap the
    // existing RespondStartupRecoveryPromptRequest in a v1 envelope.
    public Task<CommandResponse?> RespondStartupRecoveryPromptAsync(
        string promptId,
        string tileId,
        string actionId,
        DateTimeOffset? stopAt = null)
    {
        var body = new RespondStartupRecoveryPromptRequest(
            PromptId: promptId,
            TileId: tileId,
            ActionId: actionId,
            StopAt: stopAt?.UtcDateTime.ToString("O"));
        return PostJsonAsync<RespondStartupRecoveryPromptRequest, CommandResponse>("/v1/prompts/startup-recovery", body);
    }

    // Auth endpoints (v1)
    public async Task<JsonElement?> DebugTokenAsync()
        => throw NotSupportedOnV1("DebugTokenAsync");

    public async Task SignOutAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/signout");
        using var response = await SendWithAuthAsync(_httpClient, request);
        response.EnsureSuccessStatusCode();
    }

    public Task<TileQuotaResponse?> GetTileQuotaAsync()
        => GetJsonAsync<TileQuotaResponse>("/v1/quota/tiles");

    // WithStatus variants for EventDrivenPoller connection detection
    public Task<ApiResult<ExecutionView>> GetExecutionViewWithStatusAsync()
        => throw NotSupportedOnV1("GetExecutionViewWithStatusAsync (no execution_id)");

    public Task<ApiResult<V1TileListResponse>> GetTilesWithStatusAsync()
        => GetJsonWithStatusAsync<V1TileListResponse>("/v1/tiles");

    public Task<ApiResult<PendingPromptResponse>> GetPendingPromptWithStatusAsync()
        => GetJsonWithStatusAsync<PendingPromptResponse>("/v1/prompts/pending");

    public Task<ApiResult<TileQuotaResponse>> GetTileQuotaWithStatusAsync()
        => GetJsonWithStatusAsync<TileQuotaResponse>("/v1/quota/tiles");

    // Google Calendar integration: excluded from the current v1 recovery phase
    // per PROJECT-TRUTH. The desktop surfaces a clear "not supported" result
    // instead of silently calling a v0 /auth/integrations/* endpoint.
    public Task<IntegrationSettingsResponse?> GetIntegrationSettingsAsync()
        => throw NotSupportedOnV1("GetIntegrationSettingsAsync (Google Calendar excluded from v1 recovery)");

    public Task<IntegrationSettingsResponse?> UpdateGoogleCalendarIntegrationAsync(
        bool? connected = null,
        bool? canRead = null,
        bool? canWrite = null,
        string? accountEmail = null,
        string? selectedCalendarId = null,
        string? syncMode = null,
        string? readPolicy = null,
        string? writePolicy = null,
        List<string>? grantedScopes = null,
        string? lastSyncedAt = null)
        => throw NotSupportedOnV1("UpdateGoogleCalendarIntegrationAsync (Google Calendar excluded from v1 recovery)");

    public Task<CalendarSyncPlanPreviewResponse?> GetCalendarSyncPlanPreviewAsync()
        => throw NotSupportedOnV1("GetCalendarSyncPlanPreviewAsync (Google Calendar excluded from v1 recovery)");

    private static long ResolveDurationMinutes(string? startAt, string? endAt)
    {
        if (!DateTimeOffset.TryParse(startAt, out var start) || !DateTimeOffset.TryParse(endAt, out var end))
        {
            return 0;
        }

        var minutes = (long)(end - start).TotalMinutes;
        return minutes > 0 ? minutes : 0;
    }
}

public class IntegrationSettingsResponse
{
    [JsonPropertyName("google_calendar")]
    public GoogleCalendarIntegrationResponse GoogleCalendar { get; set; } = new();
}

public class GoogleCalendarIntegrationResponse
{
    [JsonPropertyName("connected")]
    public bool Connected { get; set; }

    [JsonPropertyName("can_read")]
    public bool CanRead { get; set; } = true;

    [JsonPropertyName("can_write")]
    public bool CanWrite { get; set; } = true;

    [JsonPropertyName("provider_status")]
    public string ProviderStatus { get; set; } = "disconnected";

    [JsonPropertyName("account_email")]
    public string? AccountEmail { get; set; }

    [JsonPropertyName("selected_calendar_id")]
    public string? SelectedCalendarId { get; set; }

    [JsonPropertyName("granted_scopes")]
    public List<string> GrantedScopes { get; set; } = [];

    [JsonPropertyName("sync_mode")]
    public string SyncMode { get; set; } = "push_only";

    [JsonPropertyName("read_policy")]
    public string ReadPolicy { get; set; } = "import_and_block_scheduling";

    [JsonPropertyName("write_policy")]
    public string WritePolicy { get; set; } = "tastile_owned_only";

    [JsonPropertyName("last_synced_at")]
    public string? LastSyncedAt { get; set; }

    [JsonPropertyName("last_full_sync_at")]
    public string? LastFullSyncAt { get; set; }
}

public class CalendarSyncPlanPreviewResponse
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "google_calendar";

    [JsonPropertyName("selected_calendar_id")]
    public string? SelectedCalendarId { get; set; }

    [JsonPropertyName("sync_mode")]
    public string SyncMode { get; set; } = "push_only";

    [JsonPropertyName("read_policy")]
    public string ReadPolicy { get; set; } = "import_and_block_scheduling";

    [JsonPropertyName("write_policy")]
    public string WritePolicy { get; set; } = "tastile_owned_only";
}

// v1/14 read model wire shape for GET /v1/calendar/* and
// GET /v1/timeline/today: a flat array of TimelineItemRead. Only the
// fields the desktop timeline projection consumes are modeled; the
// remaining members (owner embed, visual, inside, split_*, violations)
// are ignored by System.Text.Json.
public class CoreTimelineItemResponse
{
    [JsonPropertyName("tile_id")]
    public string? TileId { get; set; }

    [JsonPropertyName("content")]
    public CoreTimelineContentResponse? Content { get; set; }

    [JsonPropertyName("role")]
    public int Role { get; set; }

    [JsonPropertyName("span")]
    public CoreTimelineSpanResponse? Span { get; set; }

    [JsonPropertyName("resolution")]
    public CoreTimelineResolutionResponse? Resolution { get; set; }
}

public class CoreTimelineContentResponse
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public class CoreTimelineSpanResponse
{
    [JsonPropertyName("start")]
    public string? Start { get; set; }

    [JsonPropertyName("end")]
    public string? End { get; set; }
}

public class CoreTimelineResolutionResponse
{
    // ResolutionState: 0=Open, 1=Closed, 2=Blocked (v1/14 §3).
    [JsonPropertyName("state")]
    public int State { get; set; }
}
