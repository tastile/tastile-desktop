using System.Text.Json;
using TastileDesktop.Models;

namespace TastileDesktop.Services;

/// <summary>
/// Reverse of <see cref="CreateTileSourceMapper"/>: hydrates the
/// recurring edit form from the `GET /v1/source-tiles/{id}` detail
/// document (the same JSON the sync entity kind=1 carries, v1/14 §6-2).
/// Only generation kinds 1 (interval/weekly cadence) and 3 (monthly)
/// are expressible in the recurring form; anything else is rejected
/// with an explicit error key instead of being silently rewritten
/// (desktop#80). Pure and OS-independent so the mapping is
/// unit-testable.
/// </summary>
public static class CreateTileSourceHydrator
{
    private const long MillisPerMinute = 60_000L;
    private const long MillisPerHour = 3_600_000L;
    private const long DayMs = 86_400_000L;

    /// <summary>
    /// Fills <paramref name="state"/> from the detail read-back. Returns
    /// false with <paramref name="errorKey"/> set when the persisted
    /// schedule cannot be represented by the recurring form.
    /// </summary>
    public static bool TryHydrateState(
        JsonElement detail,
        CreateTileFormState state,
        out string? errorKey)
    {
        state.ObjectiveMode = "recurring";
        state.WorkflowKind = CreateTileWorkflowKind.Recurring;
        state.RepeatMode = CreateTileRepeatMode.Daily;
        errorKey = null;

        if (!detail.TryGetProperty("definition", out var definition) ||
            definition.ValueKind != JsonValueKind.Object ||
            !definition.TryGetProperty("tile", out var tile) ||
            tile.ValueKind != JsonValueKind.Object ||
            !detail.TryGetProperty("source", out var source) ||
            source.ValueKind != JsonValueKind.Object ||
            !source.TryGetProperty("schedule", out var schedule) ||
            schedule.ValueKind != JsonValueKind.Object)
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }

        state.Title = ReadString(tile, "title") ?? string.Empty;
        state.Description = ReadString(tile, "description");
        state.ColorHex = ReadString(tile, "color");

        var durationMs = ReadLong(schedule, "required_duration_ms");
        if (durationMs is > 0)
        {
            var minutes = durationMs.Value / MillisPerMinute;
            state.WorkHours = (int)(minutes / 60);
            state.WorkMinutes = (int)(minutes % 60);
            state.DurationManuallyEdited = true;
        }
        HydrateWindow(schedule, durationMs ?? 0, state);

        if (!schedule.TryGetProperty("generation", out var generation) ||
            generation.ValueKind != JsonValueKind.Object ||
            !generation.TryGetProperty("kind", out var kindElement) ||
            !kindElement.TryGetInt32(out var kind))
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }

        switch (kind)
        {
            case 1:
                return TryHydrateRecurringGeneration(generation, state, out errorKey);
            case 3:
                return TryHydrateMonthlyGeneration(generation, state, out errorKey);
            default:
                // kind 0 (one-time `at`) and 2 (demand-driven condition)
                // have no recurring-form representation.
                errorKey = "CreateTile_SourceScheduleUnsupported";
                return false;
        }
    }

    private static bool TryHydrateRecurringGeneration(
        JsonElement generation,
        CreateTileFormState state,
        out string? errorKey)
    {
        errorKey = null;
        var intervalMs = ReadLong(generation, "interval_ms");
        var weekdayMask = ReadInt(generation, "weekday_mask");

        if (intervalMs == DayMs)
        {
            if (weekdayMask is > 0)
            {
                state.RepeatMode = CreateTileRepeatMode.Weekly;
                state.RecurrenceFrequency = "weekly";
                state.RecurrenceInterval = 1;
                state.RecurrenceWeekdays = MaskToWeekdays(weekdayMask.Value);
            }
            else
            {
                state.RepeatMode = CreateTileRepeatMode.Daily;
                state.RecurrenceFrequency = "daily";
                state.RecurrenceInterval = 1;
            }
        }
        else if (intervalMs is > 0)
        {
            // A weekday mask on a non-daily cadence cannot be expressed by
            // the interval form — refuse rather than dropping the filter
            // on the next cadence edit.
            if (weekdayMask is > 0)
            {
                errorKey = "CreateTile_SourceScheduleUnsupported";
                return false;
            }
            state.RepeatMode = CreateTileRepeatMode.Interval;
            state.RecurrenceFrequency = "interval";
            if (!TryDecomposeInterval(intervalMs.Value, out var value, out var unit))
            {
                errorKey = "CreateTile_SourceScheduleUnsupported";
                return false;
            }
            state.IntervalValue = value;
            state.IntervalUnit = unit;
        }
        else
        {
            errorKey = "CreateTile_SourceScheduleUnsupported";
            return false;
        }

        if (ReadInstant(generation, "starts_at") is { } startsAt)
        {
            state.RecurrenceValidFromEnabled = true;
            state.RecurrenceValidFromDate = startsAt;
        }
        if (ReadInstant(generation, "ends_at") is { } endsAt)
        {
            state.RecurringEndDate = endsAt;
        }
        return true;
    }

    private static bool TryHydrateMonthlyGeneration(
        JsonElement generation,
        CreateTileFormState state,
        out string? errorKey)
    {
        errorKey = null;
        state.RepeatMode = CreateTileRepeatMode.Monthly;
        state.RecurrenceFrequency = "monthly";
        state.RecurrenceInterval = 1;

        if (!generation.TryGetProperty("monthly_rule", out var rule) ||
            rule.ValueKind != JsonValueKind.Object ||
            !rule.TryGetProperty("kind", out var ruleKindElement) ||
            !ruleKindElement.TryGetInt32(out var ruleKind))
        {
            errorKey = "CreateTile_SourceScheduleUnsupported";
            return false;
        }

        if (ruleKind == 0)
        {
            state.MonthlyKind = CreateTileMonthlyKind.ByDay;
            if (rule.TryGetProperty("day_of_month", out var dayElement) &&
                dayElement.TryGetInt32(out var day))
            {
                state.MonthlyDayOfMonth = Math.Clamp(day, 1, 31);
            }
        }
        else if (ruleKind == 1)
        {
            state.MonthlyKind = CreateTileMonthlyKind.ByWeekday;
            if (rule.TryGetProperty("week_of_month", out var weekElement) &&
                weekElement.TryGetInt32(out var week))
            {
                state.MonthlyWeekOfMonth = Math.Clamp(week, 1, 5);
            }
            if (rule.TryGetProperty("weekday", out var weekdayElement) &&
                weekdayElement.TryGetInt32(out var isoWeekday))
            {
                // Core `weekday` is ISO 1=Mon..7=Sun; the desktop chips
                // are Sunday-first 0=Sun..6=Sat.
                state.MonthlyWeekday = isoWeekday == 7 ? 0 : Math.Clamp(isoWeekday - 1, 0, 6);
            }
        }
        else
        {
            errorKey = "CreateTile_SourceScheduleUnsupported";
            return false;
        }

        if (ReadInstant(generation, "starts_at") is { } startsAt)
        {
            state.RecurrenceValidFromEnabled = true;
            state.RecurrenceValidFromDate = startsAt;
        }
        if (ReadInstant(generation, "ends_at") is { } endsAt)
        {
            state.RecurringEndDate = endsAt;
        }
        return true;
    }

    /// <summary>
    /// Maps the persisted `SourceWindow` offsets back onto the form's
    /// time-model fields. The mapping mirrors
    /// <see cref="CreateTileSourceMapper"/>'s forward direction: a
    /// whole-day window means duration-only, a window exactly one
    /// duration wide means a single anchor time, and any other
    /// start&lt;end pair is a time range. Values the form cannot
    /// re-author are still hydrated — the update path preserves
    /// unchanged members verbatim, so fidelity is only required for
    /// fields the user actually edits.
    /// </summary>
    public static void HydrateWindow(JsonElement schedule, long durationMs, CreateTileFormState state)
    {
        if (!schedule.TryGetProperty("window", out var window) ||
            window.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var startMs = ReadLong(window, "start_offset_ms") ?? 0;
        var endMs = ReadLong(window, "end_offset_ms") ?? 0;
        if (endMs <= startMs)
        {
            return;
        }

        if (startMs == 0 && endMs == DayMs)
        {
            state.TimeModel = CreateTileTimeModel.DurationOnly;
            return;
        }

        state.TimeModel = CreateTileTimeModel.FixedWindow;
        var spanMs = endMs - startMs;
        if (spanMs == durationMs && durationMs > 0)
        {
            // Single anchor: forward mapping emits (start, start+duration).
            state.TimeOfDayStart = TimeSpan.FromMilliseconds(startMs);
            state.TimeOfDayEnd = null;
            return;
        }
        state.TimeOfDayStart = TimeSpan.FromMilliseconds(startMs);
        state.TimeOfDayEnd = TimeSpan.FromMilliseconds(endMs);
    }

    /// <summary>
    /// Core `weekday_mask` is bit0=Mon..bit6=Sun; the desktop weekday
    /// chips are Sunday-first 0=Sun..6=Sat (inverse of
    /// <see cref="CreateTileSourceMapper"/>'s WeekdayMask).
    /// </summary>
    private static List<int> MaskToWeekdays(int mask)
    {
        var days = new List<int>();
        for (var bit = 0; bit < 7; bit++)
        {
            if ((mask & (1 << bit)) == 0)
            {
                continue;
            }
            // bit b corresponds to ISO weekday b+1 (1=Mon..7=Sun); the UI
            // index is 0=Sun..6=Sat, i.e. ISO 7 -> 0, ISO n -> n-1.
            var iso = bit + 1;
            days.Add(iso == 7 ? 0 : iso - 1);
        }
        return days;
    }

    private static bool TryDecomposeInterval(long intervalMs, out int value, out string unit)
    {
        if (intervalMs % DayMs == 0)
        {
            value = (int)(intervalMs / DayMs);
            unit = "day";
            return true;
        }
        if (intervalMs % MillisPerHour == 0)
        {
            value = (int)(intervalMs / MillisPerHour);
            unit = "hour";
            return true;
        }
        if (intervalMs % MillisPerMinute == 0)
        {
            value = (int)(intervalMs / MillisPerMinute);
            unit = "min";
            return true;
        }
        value = 0;
        unit = string.Empty;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static int? ReadInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var value))
        {
            return null;
        }
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(value.GetString(), out var i) => i,
            _ => null,
        };
    }

    private static long? ReadLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var value))
        {
            return null;
        }
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var l) => l,
            JsonValueKind.String when long.TryParse(value.GetString(), out var l) => l,
            _ => null,
        };
    }

    private static DateTimeOffset? ReadInstant(JsonElement element, string name)
    {
        var raw = ReadString(element, name);
        return !string.IsNullOrWhiteSpace(raw) &&
            DateTimeOffset.TryParse(raw, out var instant)
                ? instant
                : null;
    }
}
