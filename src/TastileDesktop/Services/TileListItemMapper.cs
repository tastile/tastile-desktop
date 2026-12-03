using TastileDesktop.Models;
using TastileDesktop.ViewModels;

namespace TastileDesktop.Services;

public static class TileListItemMapper
{
    public static TileListItem Map(TileView tv)
    {
        var recFromTemporal = tv.Recurrence;
        var recFromObjective = tv.Objective?.Recurrence;
        var effectiveRecurrence = recFromTemporal ?? recFromObjective;

        var recurrenceSettings = effectiveRecurrence != null
            ? $"every {effectiveRecurrence.StepMin}min ({effectiveRecurrence.WindowStartMin}-{effectiveRecurrence.WindowEndMin})"
            : null;

        return new TileListItem
        {
            Id = tv.Id,
            Title = tv.Title,
            Lifecycle = tv.Lifecycle,
            WorkedMinutes = tv.WorkedMinutes,
            NextAction = tv.NextAction,
            DoneDefinition = tv.DoneDefinition,
            TargetWorkMin = tv.TargetWorkMin,
            TargetRestMin = tv.TargetRestMin,
            DoneRule = tv.DoneRule,
            ObjectiveMode = tv.ObjectiveMode,
            ProgressPercent = tv.TargetWorkMin.HasValue && tv.TargetWorkMin.Value > 0
                ? Math.Clamp((double)tv.WorkedMinutes / tv.TargetWorkMin.Value * 100d, 0d, 100d)
                : 0d,
            ProjectedNextStartAt = tv.ProjectedNextStartAt,
            NextStartLabel = TileTimeDisplayResolver.ResolveNextStartLabel(tv.ProjectedNextStartAt, tv.Temporal?.Tz),
            FixedStart = tv.Temporal?.FixedStart,
            ActiveStart = tv.Temporal?.ActiveStart,
            FixedEnd = tv.Temporal?.FixedEnd,
            ActiveEnd = tv.Temporal?.ActiveEnd,
            ReleaseAt = tv.Temporal?.ReleaseAt,
            DueAt = tv.Temporal?.DueAt,
            Tz = tv.Temporal?.Tz,
            InterruptPenalty = tv.Interruption?.InterruptPenalty ?? 0,
            ResumePenalty = tv.Interruption?.ResumePenalty ?? 0,
            BreakSplitsWork = tv.Interruption?.BreakSplitsWork ?? false,
            ExternalInterruptOnly = tv.Interruption?.ExternalInterruptOnly ?? false,
            AutoStart = tv.Automation?.AutoStart ?? false,
            AutoComplete = tv.Automation?.AutoComplete ?? false,
            SemanticRole = tv.SemanticRole,
            Labels = tv.Labels,
            RecurrenceSettings = recurrenceSettings,
            RecurrenceFromObjective = recFromObjective,
            RecurrenceStepMin = effectiveRecurrence?.StepMin,
            RecurrenceWindowStartMin = effectiveRecurrence?.WindowStartMin,
            RecurrenceWindowEndMin = effectiveRecurrence?.WindowEndMin,
            RecurrenceExpression = effectiveRecurrence?.Expression,
            IsSourceTile = tv.Source is not null,
        };
    }

    /// <summary>
    /// Maps a v1 `TileListView` row (`GET /v1/tiles`). Numeric lifecycle /
    /// objective_mode / done_rule constants are translated to the lowercase
    /// strings the Tiles window and status actions already understand
    /// (desktop#103).
    /// </summary>
    public static TileListItem Map(V1TileListItem item)
    {
        var recurrence = item.Recurrence;
        var recurrenceSettings = recurrence is not null
            ? $"every {recurrence.StepMin}min ({recurrence.WindowStartMin}-{recurrence.WindowEndMin})"
            : null;

        return new TileListItem
        {
            Id = item.Id,
            Title = item.Title,
            Lifecycle = item.Lifecycle switch
            {
                0 => "ready",
                1 => "started",
                2 => "done",
                3 => "closed",
                _ => "ready",
            },
            WorkedMinutes = item.WorkedMinutes,
            NextAction = item.NextAction,
            DoneDefinition = item.DoneDefinition,
            TargetWorkMin = item.TargetWorkMin,
            TargetRestMin = item.TargetRestMin,
            DoneRule = item.DoneRule switch
            {
                0 => "manual",
                1 => "time_reached",
                2 => "interval_end",
                _ => null,
            },
            ObjectiveMode = item.ObjectiveMode switch
            {
                0 => "finish_once",
                1 => "recurring",
                2 => "maximize_within_interval",
                3 => "label_only",
                _ => null,
            },
            ProgressPercent = item.TargetWorkMin.HasValue && item.TargetWorkMin.Value > 0
                ? Math.Clamp((double)item.WorkedMinutes / item.TargetWorkMin.Value * 100d, 0d, 100d)
                : 0d,
            ProjectedNextStartAt = item.ProjectedNextStartAt,
            NextStartLabel = TileTimeDisplayResolver.ResolveNextStartLabel(item.ProjectedNextStartAt, item.Temporal?.Tz),
            FixedStart = item.Temporal?.FixedStart,
            ActiveStart = item.Temporal?.ActiveStart,
            FixedEnd = item.Temporal?.FixedEnd,
            ActiveEnd = item.Temporal?.ActiveEnd,
            ReleaseAt = item.Temporal?.ReleaseAt,
            DueAt = item.Temporal?.DueAt,
            Tz = item.Temporal?.Tz,
            SemanticRole = item.ObjectiveMode == 3 ? "label" : null,
            Labels = item.Labels,
            RecurrenceSettings = recurrenceSettings,
            RecurrenceStepMin = recurrence?.StepMin,
            RecurrenceWindowStartMin = recurrence?.WindowStartMin,
            RecurrenceWindowEndMin = recurrence?.WindowEndMin,
            RecurrenceExpression = recurrence?.Expression,
            IsSourceTile = item.Source is not null,
        };
    }
}
