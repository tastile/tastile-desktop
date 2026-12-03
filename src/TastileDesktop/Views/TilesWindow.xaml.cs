using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TastileDesktop.Models;
using TastileDesktop.Services;
using TastileDesktop.ViewModels;

namespace TastileDesktop.Views;

public sealed partial class TilesWindow : Window, INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
    private readonly CoreApiClient _api = new(
        getAccessToken: Services.AuthService.Instance.GetAccessTokenAsync,
        refreshTokens: Services.BetterAuthAuthService.Instance.RefreshAsync);
    private readonly SettingsService _settings = new();
    private readonly PromptToastDisplayService _promptToast = PromptToastDisplayService.Instance;
    private readonly TilesWindowLiveUpdateBridge _liveUpdateBridge;

    public ObservableCollection<TileListItem> ReadyTiles { get; } = new();
    public ObservableCollection<TileListItem> StartedTiles { get; } = new();
    public ObservableCollection<TileListItem> DoneTiles { get; } = new();

    private string _viewMode = "by_state";
    private string _searchQuery = string.Empty;
    private int _readyLimit = 4;
    private int _startedLimit = 4;
    private int _doneLimit = 4;

    private int _readyTotal = 0;
    private int _startedTotal = 0;
    private int _doneTotal = 0;

    private string _readyCountDisplay = "0";
    private string _startedCountDisplay = "0";
    private string _doneCountDisplay = "0";
    private string _readyMoreDisplay = string.Empty;
    private string _startedMoreDisplay = string.Empty;
    private string _doneMoreDisplay = string.Empty;

    public string ReadyCountDisplay
    {
        get => _readyCountDisplay;
        private set => SetField(ref _readyCountDisplay, value);
    }
    public string StartedCountDisplay
    {
        get => _startedCountDisplay;
        private set => SetField(ref _startedCountDisplay, value);
    }
    public string DoneCountDisplay
    {
        get => _doneCountDisplay;
        private set => SetField(ref _doneCountDisplay, value);
    }
    public string ReadyMoreDisplay
    {
        get => _readyMoreDisplay;
        private set => SetField(ref _readyMoreDisplay, value);
    }
    public string StartedMoreDisplay
    {
        get => _startedMoreDisplay;
        private set => SetField(ref _startedMoreDisplay, value);
    }
    public string DoneMoreDisplay
    {
        get => _doneMoreDisplay;
        private set => SetField(ref _doneMoreDisplay, value);
    }

    public TilesWindow(EventDrivenPoller tilesChangedSource)
    {
        ArgumentNullException.ThrowIfNull(tilesChangedSource);
        InitializeComponent();
        _liveUpdateBridge = new TilesWindowLiveUpdateBridge(tilesChangedSource, RefreshTilesAsync);
        FloatingWindowHelper.Configure(this, TitleBarArea, 720, 760);
        _ = RefreshTilesAsync();
        Closed += OnWindowClosed;
    }

    private async Task RefreshTilesAsync()
    {
        try
        {
            // v1 `GET /v1/tiles` returns every owner tile as `TileListView`
            // rows with a numeric lifecycle; `view_mode`/`lifecycle`/`search`
            // filters are v0-only and ignored server-side, so this window
            // fetches all pages once and classifies/filters client-side
            // (desktop#103).
            var items = new List<V1TileListItem>();
            string? cursor = null;
            for (var page = 0; page < 10; page++)
            {
                var response = await _api.GetTilesAsync(_viewMode, limit: 500, cursor: cursor);
                if (response?.Items is null) break;
                items.AddRange(response.Items);
                cursor = response.NextCursor;
                if (string.IsNullOrEmpty(cursor)) break;
            }

            var search = string.IsNullOrWhiteSpace(_searchQuery) ? null : _searchQuery.Trim();
            var filtered = items.Where(item => MatchesSearch(item, search)).ToList();

            var ready = filtered.Where(i => i.Lifecycle == 0)
                .OrderBy(i => i.ProjectedNextStartAt is null)
                .ThenBy(i => i.ProjectedNextStartAt, StringComparer.Ordinal)
                .Select(TileListItemMapper.Map).ToList();
            var started = filtered.Where(i => i.Lifecycle == 1).Select(TileListItemMapper.Map).ToList();
            var done = filtered.Where(i => i.Lifecycle == 2)
                .OrderByDescending(i => i.Temporal?.ActiveEnd ?? i.Temporal?.FixedEnd ?? string.Empty, StringComparer.Ordinal)
                .Select(TileListItemMapper.Map).ToList();

            _readyTotal = ready.Count;
            _startedTotal = started.Count;
            _doneTotal = done.Count;

            ReadyTiles.Clear();
            foreach (var tile in ready.Take(_readyLimit)) ReadyTiles.Add(tile);
            StartedTiles.Clear();
            foreach (var tile in started.Take(_startedLimit)) StartedTiles.Add(tile);
            DoneTiles.Clear();
            foreach (var tile in done.Take(_doneLimit)) DoneTiles.Add(tile);

            ReadyCountDisplay = _readyTotal.ToString();
            StartedCountDisplay = _startedTotal.ToString();
            DoneCountDisplay = _doneTotal.ToString();

            ReadyMoreDisplay = _readyTotal > _readyLimit ? $"他{_readyTotal - _readyLimit}件 ▼" : string.Empty;
            StartedMoreDisplay = _startedTotal > _startedLimit ? $"他{_startedTotal - _startedLimit}件 ▼" : string.Empty;
            DoneMoreDisplay = _doneTotal > _doneLimit ? $"他{_doneTotal - _doneLimit}件 ▼" : string.Empty;

            var showByState = _viewMode == "by_state";
            ReadySection.Visibility = showByState ? Visibility.Visible : Visibility.Collapsed;
            StartedSection.Visibility = showByState ? Visibility.Visible : Visibility.Collapsed;
            DoneSection.Visibility = showByState ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TilesWindow] RefreshTilesAsync error: {ex.Message}");
        }
    }

    private static bool MatchesSearch(V1TileListItem item, string? search)
    {
        if (search is null) return true;
        if (item.Title.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        return item.Labels?.Any(l => l.Contains(search, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private void OnViewByStateClick(object sender, RoutedEventArgs e)
    {
        _viewMode = "by_state";
        _ = RefreshTilesAsync();
    }

    private void OnViewByGroupClick(object sender, RoutedEventArgs e)
    {
        _viewMode = "by_group";
        _ = RefreshTilesAsync();
    }

    private void OnViewByProjectClick(object sender, RoutedEventArgs e)
    {
        _viewMode = "by_project";
        _ = RefreshTilesAsync();
    }

    private void OnViewByTagClick(object sender, RoutedEventArgs e)
    {
        _viewMode = "by_tag";
        _ = RefreshTilesAsync();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            _searchQuery = textBox.Text;
            _ = RefreshTilesAsync();
        }
    }

    private void OnReadyHeaderClick(object sender, RoutedEventArgs e)
    {
        _readyLimit = _readyLimit >= 64 ? 4 : _readyLimit * 4;
        _ = RefreshTilesAsync();
    }

    private void OnStartedHeaderClick(object sender, RoutedEventArgs e)
    {
        _startedLimit = _startedLimit >= 64 ? 4 : _startedLimit * 4;
        _ = RefreshTilesAsync();
    }

    private void OnDoneHeaderClick(object sender, RoutedEventArgs e)
    {
        _doneLimit = _doneLimit >= 64 ? 4 : _doneLimit * 4;
        _ = RefreshTilesAsync();
    }

    private async void OnTileStatusClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not string tileId || string.IsNullOrWhiteSpace(tileId)) return;

        var allTiles = ReadyTiles.Concat(StartedTiles).Concat(DoneTiles);
        var tile = allTiles.FirstOrDefault(t => t.Id == tileId);
        if (tile == null) return;

        var lifecycle = tile.Lifecycle?.Trim().ToLowerInvariant();
        if (lifecycle == "ready" || lifecycle == "started")
        {
            await RequestPromptForTileAsync(tileId);
        }
        else if (lifecycle == "done")
        {
            // NF04-D05: restart goes through the offline command outbox
            // (StartTile → StartExecution chain), never a direct call.
            await StartTileExecutionAsync(tileId);
        }
    }

    /// <summary>
    /// NF04-D05: starts an execution for the tile via the shared
    /// outbox-backed command service. Queued offline when unreachable;
    /// conflicts surface in the Execute window's pending-operations list.
    /// </summary>
    private async Task StartTileExecutionAsync(string tileId)
    {
        try
        {
            var runtime = OfflineCommandRuntime.Shared;
            runtime.EnsureSyncStream();
            var result = await runtime.Commands.StartTileExecutionAsync(tileId);
            if (!result.Accepted)
            {
                App.DebugLog($"[TilesWindow] Start rejected for {tileId}: {result.Message}");
            }
            else
            {
                App.DebugLog($"[TilesWindow] Start queued for {tileId} (seq={result.Seq})");
            }
        }
        catch (Exception ex)
        {
            App.DebugLog($"[TilesWindow] Start failed for {tileId}: {ex.Message}");
        }
        await RefreshTilesAsync();
    }

    private async void OnTileStartClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not string tileId) return;
        await StartTileExecutionAsync(tileId);
    }

    private async Task RequestPromptForTileAsync(string tileId)
    {
        try
        {
            var response = await _api.RequestPromptAsync(tileId);
            if (response?.Ok == true && response.Prompt != null)
            {
                _promptToast.ShowPrompt(
                    response.Prompt,
                    5,
                    async (actionId, stopAt) =>
                    {
                        _promptToast.Hide();
                        var dispatch = await PromptActionDispatcher.ExecuteAsync(
                            _api,
                            response.Prompt,
                            actionId,
                            stopAt,
                            fallbackTileId: tileId,
                            defaultBreakMinutes: _settings.Current.DefaultBreakMinutes,
                            commands: OfflineCommandRuntime.Shared.Commands);
                        if (!dispatch.IsResolved)
                        {
                            App.DebugLog($"[TilesWindow] Unknown prompt action: {actionId}");
                        }
                        else if (!string.IsNullOrWhiteSpace(dispatch.Error))
                        {
                            App.DebugLog($"[TilesWindow] Prompt action failed: {dispatch.ResolvedActionId}, error: {dispatch.Error}");
                        }
                        await RefreshTilesAsync();
                    });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TilesWindow] RequestPromptForTileAsync error: {ex.Message}");
        }
    }

    private async void OnTileEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not string tileId) return;

        // NF04-D04: SourceTile rows edit the recurring definition
        // through /v1/source-tiles, not the legacy tile update path.
        var allTiles = ReadyTiles.Concat(StartedTiles).Concat(DoneTiles);
        if (allTiles.FirstOrDefault(t => t.Id == tileId)?.IsSourceTile == true)
        {
            var sourceWindow = CreateTileWindow.ForSourceEdit(tileId);
            sourceWindow.Closed += async (_, _) => await RefreshTilesAsync();
            sourceWindow.Activate();
            return;
        }

        // Seed the edit form from the local read model — the
        // legacy /v1/tiles/{id}/editable endpoint only returns a boolean
        // on v1, and offline editing must not depend on the network.
        var freshTile = OfflineCommandRuntime.Shared.GetEditableTile(tileId);
        if (freshTile == null) return;

        var editTileId = freshTile.Id;
        var createWindow = new CreateTileWindow(editTileId, freshTile);
        createWindow.Closed += async (_, _) => await RefreshTilesAsync();
        createWindow.Activate();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _liveUpdateBridge.Dispose();
        Closed -= OnWindowClosed;
    }
}
