using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TastileDesktop.Models;
using TastileDesktop.Resources;
using TastileDesktop.Services;

namespace TastileDesktop.Views;

/// <summary>
/// Reflow dialog for a SourceTile (desktop#80): picks a date range,
/// previews the placement outcome via `POST
/// /v1/source-tiles/{id}/reflow/preview` (read-only dry-run, never
/// enqueued), then applies via the outbox-backed `POST
/// /v1/source-tiles/{id}/reflow` command with the revision observed when
/// the dialog opened. Unplaced occurrences and their blocked reasons
/// (v1/09) are listed so a partial reflow is never silent.
/// </summary>
public sealed partial class ReflowSourceWindow : Window
{
    private readonly string _sourceTileId;
    private readonly long _expectedRevision;

    /// <summary>Raised after the apply command is accepted into the outbox.</summary>
    public event EventHandler? Applied;

    public ReflowSourceWindow(string sourceTileId, long expectedRevision, string? sourceTitle = null)
    {
        InitializeComponent();
        FloatingWindowHelper.ApplyWindowTheme(this);
        _sourceTileId = sourceTileId;
        _expectedRevision = expectedRevision;

        SourceTitleText.Text = string.IsNullOrWhiteSpace(sourceTitle)
            ? Strings.Get("ReflowSource_Title")
            : sourceTitle;
        HintText.Text = Strings.Get("ReflowSource_Hint");
        StartLabelText.Text = Strings.Get("ReflowSource_RangeStart");
        EndLabelText.Text = Strings.Get("ReflowSource_RangeEnd");
        PreviewButton.Content = Strings.Get("ReflowSource_Preview");
        ApplyButton.Content = Strings.Get("ReflowSource_Apply");

        var today = DateTimeOffset.Now.Date;
        StartDatePicker.Date = today;
        // Default range mirrors the materialization horizon: today + 30d.
        EndDatePicker.Date = today.AddDays(30);

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId)
            ?.Resize(new Windows.Graphics.SizeInt32(520, 640));
    }

    private bool TryReadRange(out DateTimeOffset start, out DateTimeOffset end)
    {
        start = default;
        end = default;
        // CalendarDatePicker.Date is a non-nullable DateTimeOffset, so both
        // bounds are always present; the pattern match on a value type was
        // never exhaustive.
        var startDate = StartDatePicker.Date;
        var endDate = EndDatePicker.Date;
        // The pickers are date-granular; the reflow range is half-open
        // [start, end), so the selected end date covers through its last
        // instant — modelled as the following local midnight.
        start = new DateTimeOffset(startDate.DateTime, startDate.Offset);
        end = new DateTimeOffset(endDate.DateTime, endDate.Offset).AddDays(1);
        return end > start;
    }

    private ReflowSourceTileCommandPayload BuildPayload()
    {
        TryReadRange(out var start, out var end);
        return new ReflowSourceTileCommandPayload(new SpanWire(
            Start: start.ToUniversalTime().ToString("O"),
            End: end.ToUniversalTime().ToString("O")));
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        if (!TryReadRange(out _, out _))
        {
            ShowError(Strings.Get("ReflowSource_RangeInvalid"));
            return;
        }

        PreviewButton.IsEnabled = false;
        try
        {
            var runtime = OfflineCommandRuntime.Shared;
            runtime.EnsureSyncStream();
            var response = await runtime.Api.PreviewSourceTileReflowAsync(
                _sourceTileId, _expectedRevision, BuildPayload());
            if (!response.IsSuccess)
            {
                ShowError(ErrorTextFor(response.StatusCode, response.Body));
                return;
            }
            if (!SourceReflowResultParser.TryParse(response.Body, out var preview, out var parseError))
            {
                ShowError(Strings.Get(parseError ?? "ReflowSource_EmptyResponse"));
                return;
            }

            var summary = string.Format(
                Strings.Get("ReflowSource_Summary"),
                preview!.OccurrenceCount,
                preview.PlacementCount,
                preview.Unplaced.Count);
            PreviewSummaryText.Text = summary;
            PreviewSummaryText.Visibility = Visibility.Visible;

            var lines = preview.Unplaced
                .Select(FormatUnplaced)
                .Where(line => !string.IsNullOrEmpty(line))
                .ToList();
            UnplacedItems.ItemsSource = lines;
            UnplacedItems.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.DebugLog($"[ReflowSourceWindow] preview failed: {ex.Message}");
            ShowError(Strings.Get("ReflowSource_Failed"));
        }
        finally
        {
            PreviewButton.IsEnabled = true;
        }
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        if (!TryReadRange(out _, out _))
        {
            ShowError(Strings.Get("ReflowSource_RangeInvalid"));
            return;
        }

        ApplyButton.IsEnabled = false;
        try
        {
            var result = await OfflineCommandRuntime.Shared.Commands
                .ReflowSourceTileAsync(
                    _sourceTileId, _expectedRevision,
                    RangeStart(), RangeEnd());
            if (result.Accepted)
            {
                Applied?.Invoke(this, EventArgs.Empty);
                Close();
                return;
            }
            ShowError(result.Message ?? Strings.Get("ReflowSource_Failed"));
        }
        catch (Exception ex)
        {
            App.DebugLog($"[ReflowSourceWindow] apply failed: {ex.Message}");
            ShowError(Strings.Get("ReflowSource_Failed"));
        }
        finally
        {
            ApplyButton.IsEnabled = true;
        }
    }

    private DateTimeOffset RangeStart()
    {
        TryReadRange(out var start, out _);
        return start;
    }

    private DateTimeOffset RangeEnd()
    {
        TryReadRange(out _, out var end);
        return end;
    }

    private string FormatUnplaced(UnplacedOccurrenceInfo unplaced)
    {
        var reason = unplaced.Reason switch
        {
            SourceBlockedReason.InsufficientCapacity => Strings.Get("ReflowSource_ReasonInsufficientCapacity"),
            SourceBlockedReason.LimitConflict => Strings.Get("ReflowSource_ReasonLimitConflict"),
            SourceBlockedReason.PriorityTieConflict => Strings.Get("ReflowSource_ReasonPriorityTieConflict"),
            _ => Strings.Get("ReflowSource_ReasonUnknown"),
        };
        var requiredMin = unplaced.RequiredDurationMs / 60_000;
        var availableMin = unplaced.AvailableDurationMs / 60_000;
        return string.Format(
            Strings.Get("ReflowSource_UnplacedLine"),
            unplaced.OccurrenceId,
            reason,
            requiredMin,
            availableMin);
    }

    private static string ErrorTextFor(int statusCode, string? body)
        => statusCode == 409
            ? Strings.Get("ReflowSource_Conflict")
            : string.IsNullOrWhiteSpace(body)
                ? Strings.Get("ReflowSource_Failed")
                : body!;

    private void ShowError(string message)
    {
        ErrorBanner.Title = Strings.Get("CreateTile_CreateError");
        ErrorBanner.Body = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }
}
