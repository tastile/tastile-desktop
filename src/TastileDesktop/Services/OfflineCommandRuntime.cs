using System.Text.Json;
using TastileDesktop.Models;

namespace TastileDesktop.Services;

/// <summary>
/// Process-wide composition root for the offline sync stack
/// (NF04-D02/D03/D05/D06): one CoreApiClient, one local read model,
/// one sync driver, one command outbox, and the SSE stream. Windows
/// that need to submit commands (MainWindow view model, TilesWindow)
/// share this instance so a single outbox ordering and a single SSE
/// connection are preserved.
/// </summary>
public sealed class OfflineCommandRuntime : IDisposable
{
    private static readonly Lazy<OfflineCommandRuntime> SharedInstance = new(() => new OfflineCommandRuntime());

    public static OfflineCommandRuntime Shared => SharedInstance.Value;

    public CoreApiClient Api { get; }
    public LocalReadModelStore Store { get; }
    public LocalSyncService Sync { get; }
    public CommandOutbox Outbox { get; }
    public SyncCommandService Commands { get; }
    public LocalExecutionProjector Executions { get; }

    private SyncStreamService? _stream;
    private readonly object _streamGate = new();
    private bool _disposed;

    private OfflineCommandRuntime()
    {
        Api = new CoreApiClient(
            getAccessToken: AuthService.Instance.GetAccessTokenAsync,
            refreshTokens: BetterAuthAuthService.Instance.RefreshAsync);
        Store = new LocalReadModelStore(LocalReadModelStore.DefaultDbPath());
        Sync = new LocalSyncService(Api, Store);
        var outboxStore = new CommandOutboxStore(CommandOutboxStore.DefaultDbPath());
        Outbox = new CommandOutbox(outboxStore);
        Commands = new SyncCommandService(Api, Outbox, Store, Sync);
        Executions = new LocalExecutionProjector(Store);
    }

    /// <summary>
    /// Starts the SSE change-notification consumer exactly once.
    /// Idempotent; safe to call from every window that wants live sync.
    /// </summary>
    public void EnsureSyncStream()
    {
        lock (_streamGate)
        {
            if (_disposed)
            {
                return;
            }
            _stream ??= new SyncStreamService(Api, Sync);
            _stream.Start();
        }
    }

    /// <summary>
    /// Builds the edit-form seed (`EditableTileView`) for `tileId` from
    /// the local read model. The legacy `GET /v1/tiles/{id}/editable`
    /// endpoint only returns `{editable: bool}` on v1 and the legacy
    /// temporal/objective fields have no v1 counterpart, so only the
    /// title is populated; the rest stays null and the form degrades to
    /// title/description editing (NF04-D04).
    /// </summary>
    public EditableTileView? GetEditableTile(string tileId)
    {
        var tile = Executions.GetTile(tileId);
        if (tile is null)
        {
            return null;
        }
        return new EditableTileView(
            Id: tile.TileId,
            Title: tile.Title ?? tile.TileId,
            NextAction: null,
            DoneDefinition: null,
            Temporal: null,
            Objective: null,
            Interruption: null,
            Automation: null,
            Annotation: null);
    }

    /// <summary>
    /// SourceTile detail document (v1/14 §17 shape: `source` /
    /// `definition` / `relations` / `occurrences` / `placements`) from
    /// the local read model — sync entity kind=1 carries the same JSON
    /// as `GET /v1/source-tiles/{id}` (v1/14 §6-2), so source editing
    /// works offline. Returns null when the entity was never synced.
    /// </summary>
    public JsonElement? GetSourceTileDetail(string sourceTileId)
        => Store.GetEntityState(SyncEntityKind.SourceTile, sourceTileId);

    /// <summary>
    /// Local-first detail read for the source edit form: the synced
    /// entity when present, otherwise a live `GET
    /// /v1/source-tiles/{id}` fallback for entities the snapshot has
    /// not delivered yet. Staleness is guarded server-side by
    /// `expected_revision` on update (409 surfaces as a conflict).
    /// </summary>
    public async Task<JsonElement?> GetSourceTileDetailAsync(
        string sourceTileId,
        CancellationToken cancellationToken = default)
    {
        var local = GetSourceTileDetail(sourceTileId);
        if (local is not null)
        {
            return local;
        }
        return await Api.GetSourceTileDetailAsync(sourceTileId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a tile/placement id shown in the UI to the SourceTile id
    /// that owns it, or null when the id is not source-backed. Source
    /// rows carry `source_tile_id == tile id`; recurring occurrences
    /// surface as placements whose read view exposes `source_tile_id`.
    /// </summary>
    public string? TryGetSourceTileIdForTileOrPlacement(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        if (GetSourceTileDetail(id) is not null)
        {
            return id;
        }
        var placement = Executions.GetPlacements().FirstOrDefault(p =>
            string.Equals(p.PlacementId, id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.TileId, id, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(placement?.SourceTileId) ? null : placement.SourceTileId;
    }

    public void Dispose()
    {
        lock (_streamGate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stream?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _stream = null;
        }
        Outbox.Store.Dispose();
        Store.Dispose();
    }
}
