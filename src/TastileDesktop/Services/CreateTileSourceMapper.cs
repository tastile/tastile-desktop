using System.Text.Json;
using System.Text.Json.Nodes;
using TastileDesktop.Models;

namespace TastileDesktop.Services;

/// <summary>
/// Maps the create-tile form state onto the canonical
/// `CreateSourceTilePayload` wire shape (`POST /v1/source-tiles`).
/// Mirrors tastile-web `quick-create-schedule-wire.ts` and the
/// tastile-cli minimal defaults: recurring intents that the legacy
/// `/v1/tiles` path rejects (410) are expressed as SourceGeneration
/// kinds 1 (interval/weekly) and 3 (monthly) instead of being dropped.
/// Pure and OS-independent so the mapping is unit-testable.
/// </summary>
public static class CreateTileSourceMapper
{
    private const long MillisPerMinute = 60_000L;
    private const long DayMs = 86_400_000L;
    private const long DefaultDurationMs = 30 * 60_000L;
    private const long HorizonDays = 30;

    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement.Clone();
    private static readonly JsonElement EmptyMetrics = EmptyArray;
    private static readonly JsonElement SplitPolicyKind0 =
        JsonDocument.Parse("""{"kind":0}""").RootElement.Clone();

    /// <summary>
    /// Builds the source-tile payload for a recurring create. Returns
    /// false with <paramref name="errorKey"/> set when the authored
    /// state cannot produce a valid generation (caller shows the
    /// localized string).
    /// </summary>
    public static bool TryBuildPayload(
        CreateTileFormState state,
        DateTimeOffset now,
        out SourceTileCreatePayloadWire? payload,
        out string? errorKey)
    {
        payload = null;
        errorKey = null;

        if (!string.Equals(state.ObjectiveMode, "recurring", StringComparison.Ordinal))
        {
            errorKey = "CreateTile_RecurringUnsupported";
            return false;
        }

        // The source-tile wire (`ScheduleTileDefinition`) has a single
        // free-text slot (`description`) and no memo field — mirror the
        // web quick-create rule: memo folds into description when the
        // description is empty, and both being set is a visible
        // validation error instead of a silent drop (desktop#80).
        if (!string.IsNullOrWhiteSpace(state.Description)
            && !string.IsNullOrWhiteSpace(state.Memo))
        {
            errorKey = "CreateTile_ValidationMemoDescriptionConflict";
            return false;
        }

        if (!TryBuildScheduleCore(state, now,
                out var durationMs, out var generation, out var window, out var horizon, out errorKey))
        {
            return false;
        }

        payload = new SourceTileCreatePayloadWire(
            Tile: new SourceTileDefinitionWire(
                Title: state.Title.Trim(),
                Description: !string.IsNullOrWhiteSpace(state.Description)
                    ? state.Description.Trim()
                    : string.IsNullOrWhiteSpace(state.Memo) ? null : state.Memo.Trim(),
                Color: string.IsNullOrWhiteSpace(state.ColorHex) ? null : state.ColorHex,
                Icon: null,
                ExternalId: null),
            Plan: new SourceTilePlanWire(
                Role: 0,
                Completion: JsonDocument.Parse(
                    """{"root":{"All":[]},"time_requirements":[],"tasks":[]}""").RootElement.Clone(),
                Planning: JsonDocument.Parse(
                    """{"placement_rules":[],"nesting_rules":[]}""").RootElement.Clone(),
                Metrics: EmptyMetrics,
                Decisions: EmptyArray,
                References: EmptyArray),
            Flows: EmptyArray,
            Schedule: JsonSerializer.SerializeToElement(
                new SourceScheduleDefinitionWire(
                    RequiredDurationMs: durationMs,
                    Generation: generation,
                    Window: window,
                    SplitPolicy: SplitPolicyKind0,
                    Priority: 0)),
            Horizon: horizon,
            // core's `CreateSourceTilePayload.relations` is a sequence
            // (`Vec<SourceRelationDefinitionPayload>` with `#[serde(default)]`).
            // An explicit `null` is rejected by serde with
            // "invalid type: null, expected a sequence", so the create
            // payload always carries an array (core#292 wire contract).
            Relations: EmptyArray);
        return true;
    }

    /// <summary>
    /// Builds the schedule sections shared by create and update:
    /// required duration, generation, window offsets, and the
    /// materialization horizon. Returns false when the authored state
    /// cannot produce a valid generation.
    /// </summary>
    private static bool TryBuildScheduleCore(
        CreateTileFormState state,
        DateTimeOffset now,
        out long durationMs,
        out JsonElement generation,
        out JsonElement window,
        out SpanWire horizon,
        out string? errorKey)
    {
        durationMs = 0;
        generation = default;
        window = default;
        horizon = null!;
        errorKey = null;

        // A window whose end is not after its start cannot be authored —
        // BuildWindow would otherwise silently collapse it to an
        // anchor window at the start time (desktop#80).
        if (state.TimeModel != CreateTileTimeModel.DurationOnly
            && state.TimeOfDayStart.HasValue
            && state.TimeOfDayEnd.HasValue
            && state.TimeOfDayEnd.Value <= state.TimeOfDayStart.Value)
        {
            errorKey = "CreateTile_ValidationRecurrenceEndAfterStart";
            return false;
        }

        durationMs = AuthoredDurationMs(state);
        // `starts_at` anchors the recurring nominal series and the window
        // offsets are minute-of-day values relative to it (mirroring the
        // web wire convention). The anchor must therefore be day-aligned:
        // a timeful `now` would shift every authored time-of-day window by
        // the current wall-clock time and can push placements across the
        // nominal's local date boundary (desktop#88).
        var anchorDate = state.RecurrenceValidFromEnabled && state.RecurrenceValidFromDate.HasValue
            ? state.RecurrenceValidFromDate.Value.ToOffset(now.Offset).Date
            : now.Date;
        var startsAt = new DateTimeOffset(anchorDate, now.Offset);
        var endsAt = state.RecurringEndDate;

        var built = BuildGeneration(state, startsAt, endsAt, now);
        if (built is null)
        {
            errorKey = "CreateTile_RecurringUnsupported";
            return false;
        }
        generation = built.Value;
        window = BuildWindow(state, durationMs);

        var horizonEnd = now.AddDays(HorizonDays);
        if (endsAt.HasValue && endsAt.Value > horizonEnd)
        {
            horizonEnd = endsAt.Value;
        }
        horizon = new SpanWire(
            Start: FormatInstant(now),
            End: FormatInstant(horizonEnd));
        return true;
    }

    /// <summary>
    /// Builds the full-replacement `PUT /v1/source-tiles/{id}` payload
    /// for a recurring edit (v1/14 §17). `PUT` replaces the whole
    /// definition, so everything the form does not author — plan
    /// internals, flows, relations, `split_policy`, `priority`, tile
    /// icon/external_id — is preserved verbatim from the detail
    /// read-back. `baseline` is the form draft captured right after
    /// hydration; members whose driving inputs did not change are kept
    /// from the persisted schedule instead of being rebuilt, so a
    /// no-op save cannot degrade values the form cannot express
    /// (desktop#80). Returns the expected revision and source tile id
    /// the caller must send with the command envelope.
    /// </summary>
    public static bool TryBuildUpdatePayload(
        CreateTileFormState state,
        DateTimeOffset now,
        JsonElement detail,
        CreateTileDraft? baseline,
        out SourceTileCreatePayloadWire? payload,
        out long expectedRevision,
        out string? sourceTileId,
        out string? errorKey)
    {
        payload = null;
        expectedRevision = 0;
        sourceTileId = null;
        errorKey = null;

        if (!string.Equals(state.ObjectiveMode, "recurring", StringComparison.Ordinal))
        {
            errorKey = "CreateTile_RecurringUnsupported";
            return false;
        }
        // Same single-slot rule as create: the wire has `description`
        // but no memo field, so memo folds in only when description is
        // empty and both-set is a visible error rather than a silent
        // drop on the full-replacement PUT (desktop#80).
        if (!string.IsNullOrWhiteSpace(state.Description)
            && !string.IsNullOrWhiteSpace(state.Memo))
        {
            errorKey = "CreateTile_ValidationMemoDescriptionConflict";
            return false;
        }
        if (!detail.TryGetProperty("definition", out var definition) ||
            definition.ValueKind != JsonValueKind.Object ||
            !definition.TryGetProperty("tile", out _) ||
            !definition.TryGetProperty("plan", out _) ||
            !detail.TryGetProperty("source", out var source) ||
            source.ValueKind != JsonValueKind.Object)
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        if (!source.TryGetProperty("revision", out var revElement) ||
            !revElement.TryGetInt64(out expectedRevision))
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        sourceTileId = source.TryGetProperty("source_tile_id", out var idElement) &&
            idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
        if (string.IsNullOrEmpty(sourceTileId))
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        // PUT replaces the whole schedule. Without the persisted schedule
        // the merge below cannot preserve unmodeled members
        // (`scope_window`, `active_condition`, `excluded_dates`,
        // `offset_min`, unknown keys), so refuse rather than silently
        // rewriting the definition with defaults (desktop#80).
        if (!source.TryGetProperty("schedule", out var readSchedule) ||
            readSchedule.ValueKind != JsonValueKind.Object)
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        // The recurring form only expresses generation kinds 1 (daily /
        // weekly / interval cadence) and 3 (monthly). A persisted kind 0
        // (one-time `at`) or 2 (demand-driven condition) source cannot be
        // edited faithfully through this form — rebuilding would silently
        // change its semantics, so reject instead of corrupting it.
        if (readSchedule.TryGetProperty("generation", out var persistedGeneration) &&
            persistedGeneration.ValueKind == JsonValueKind.Object &&
            persistedGeneration.TryGetProperty("kind", out var persistedKind) &&
            persistedKind.TryGetInt32(out var kindValue) &&
            kindValue is not (1 or 3))
        {
            errorKey = "CreateTile_SourceScheduleUnsupported";
            return false;
        }

        if (!TryBuildScheduleCore(state, now,
                out var durationMs, out var generation, out var window, out var horizon, out errorKey))
        {
            return false;
        }

        // Dirty-field tracking (desktop#80): only schedule members whose
        // driving inputs changed since hydration are rebuilt. Everything
        // else keeps the persisted value verbatim, so values the form
        // cannot express (non-minute durations, sub-day interval units,
        // non-daily range windows, `offset_min`, `excluded_dates`,
        // `scope_window`, `active_condition`) survive a save the user
        // did not intend to change. A null baseline means "no
        // hydration snapshot" — every group counts as dirty.
        var current = state.ToDraft();
        var cadenceDirty = baseline is null || CadenceChanged(baseline, current);
        var monthlyDirty = baseline is null || MonthlyChanged(baseline, current);
        var endDirty = baseline is null || baseline.RecurringEndDate != current.RecurringEndDate;
        var durationDirty = baseline is null
            || baseline.WorkHours != current.WorkHours
            || baseline.WorkMinutes != current.WorkMinutes;
        var windowDirty = baseline is null
            || baseline.TimeModel != current.TimeModel
            || baseline.TimeOfDayMode != current.TimeOfDayMode
            || baseline.TimeOfDayStart != current.TimeOfDayStart
            || baseline.TimeOfDayEnd != current.TimeOfDayEnd;

        // Tile: patch only the fields the form authors; icon/external_id
        // and any unknown keys survive from the read-back.
        var tileNode = JsonNode.Parse(definition.GetProperty("tile").GetRawText()) as JsonObject;
        if (tileNode is null)
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        tileNode["title"] = state.Title.Trim();
        tileNode["description"] = !string.IsNullOrWhiteSpace(state.Description)
            ? state.Description.Trim()
            : string.IsNullOrWhiteSpace(state.Memo) ? null : state.Memo.Trim();
        tileNode["color"] = string.IsNullOrWhiteSpace(state.ColorHex) ? null : state.ColorHex;

        var planElement = CloneElement(definition.GetProperty("plan"));
        var flowsElement = definition.TryGetProperty("flows", out var flows)
            ? CloneElement(flows)
            : EmptyArray;
        var relationsElement = definition.TryGetProperty("relations", out var relations) &&
            relations.ValueKind == JsonValueKind.Array
                ? CloneElement(relations)
                : EmptyArray;

        // Schedule: clone the persisted schedule so members the form does
        // not author (`split_policy`, `priority`, `scope_window`,
        // `active_condition`, unknown keys) survive the full replacement.
        // Form-authored members are overwritten only when their driving
        // inputs actually changed since hydration; unchanged members keep
        // the persisted value so lossy form round-trips cannot degrade
        // them (desktop#80).
        var scheduleNode = JsonNode.Parse(readSchedule.GetRawText()) as JsonObject;
        if (scheduleNode is null)
        {
            errorKey = "CreateTile_SourceReadbackMissing";
            return false;
        }
        if (durationDirty)
        {
            scheduleNode["required_duration_ms"] = durationMs;
        }
        scheduleNode["generation"] = MergeGeneration(
            generation, persistedGeneration, cadenceDirty, monthlyDirty, endDirty);
        if (windowDirty)
        {
            scheduleNode["window"] = JsonNode.Parse(window.GetRawText());
        }
        else if (durationDirty
            && readSchedule.TryGetProperty("window", out var persistedWindow)
            && persistedWindow.ValueKind == JsonValueKind.Object
            && readSchedule.TryGetProperty("required_duration_ms", out var persistedDuration)
            && persistedDuration.TryGetInt64(out var oldDurationMs)
            && persistedWindow.TryGetProperty("start_offset_ms", out var persistedStart)
            && persistedStart.TryGetInt64(out var windowStartMs)
            && persistedWindow.TryGetProperty("end_offset_ms", out var persistedEnd)
            && persistedEnd.TryGetInt64(out var windowEndMs)
            && windowEndMs - windowStartMs == oldDurationMs)
        {
            // Duration-derived window (single anchor `start..start+dur`
            // or tight `0..dur`): the form cannot re-author it from the
            // time inputs alone, so keep the persisted start offset
            // verbatim — sub-minute precision survives — and move only
            // the end by the new duration. Fixed range windows
            // (span != duration) are time-bounded, not duration-bounded,
            // and stay untouched.
            var adjustedWindow = JsonNode.Parse(persistedWindow.GetRawText()) as JsonObject;
            if (adjustedWindow is not null)
            {
                adjustedWindow["end_offset_ms"] = windowStartMs + durationMs;
                scheduleNode["window"] = adjustedWindow;
            }
        }

        payload = new SourceTileCreatePayloadWire(
            Tile: JsonSerializer.Deserialize<SourceTileDefinitionWire>(tileNode.ToJsonString())!,
            Plan: JsonSerializer.Deserialize<SourceTilePlanWire>(planElement.GetRawText())!,
            Flows: flowsElement,
            Schedule: JsonSerializer.SerializeToElement(scheduleNode),
            Horizon: horizon,
            Relations: relationsElement,
            SourceClientLocalId: definition.TryGetProperty("source_client_local_id", out var localId) &&
                localId.ValueKind == JsonValueKind.String
                    ? localId.GetString()
                    : null);
        return true;
    }

    private static JsonElement CloneElement(JsonElement element)
        => JsonDocument.Parse(element.GetRawText()).RootElement.Clone();

    /// <summary>
    /// Generation members the recurring form can author, grouped by the
    /// form inputs that drive them. Members outside every group
    /// (`excluded_dates`, `offset_min`, unknown keys) are never authored
    /// and are always preserved from the read-back.
    /// </summary>
    private static readonly HashSet<string> CadenceGenerationKeys = new(StringComparer.Ordinal)
    {
        "kind",
        "interval_ms",
        "weekday_mask",
    };

    private static readonly HashSet<string> MonthlyGenerationKeys = new(StringComparer.Ordinal)
    {
        "monthly_rule",
    };

    /// <summary>
    /// `starts_at` / `date_range_start` / `at` have no recurring-form
    /// input — the window only edits the repeat end — so they are always
    /// preserved from the read-back.
    /// </summary>
    private static readonly HashSet<string> AnchoredGenerationKeys = new(StringComparer.Ordinal)
    {
        "at",
        "starts_at",
        "date_range_start",
    };

    private static readonly HashSet<string> EndGenerationKeys = new(StringComparer.Ordinal)
    {
        "ends_at",
        "date_range_end",
    };

    private static readonly HashSet<string> AuthoredGenerationKeys = new(StringComparer.Ordinal)
    {
        "kind",
        "at",
        "starts_at",
        "interval_ms",
        "ends_at",
        "monthly_rule",
        "weekday_mask",
        "date_range_start",
        "date_range_end",
    };

    private static bool CadenceChanged(CreateTileDraft baseline, CreateTileDraft current)
        => baseline.RepeatMode != current.RepeatMode
            || baseline.IntervalValue != current.IntervalValue
            || baseline.IntervalUnit != current.IntervalUnit
            || baseline.RecurrenceFrequency != current.RecurrenceFrequency
            || baseline.RecurrenceInterval != current.RecurrenceInterval
            || !WeekdaySetsEqual(baseline.RecurrenceWeekdays, current.RecurrenceWeekdays);

    private static bool MonthlyChanged(CreateTileDraft baseline, CreateTileDraft current)
        => baseline.MonthlyKind != current.MonthlyKind
            || baseline.MonthlyDayOfMonth != current.MonthlyDayOfMonth
            || baseline.MonthlyWeekOfMonth != current.MonthlyWeekOfMonth
            || baseline.MonthlyWeekday != current.MonthlyWeekday;

    private static bool WeekdaySetsEqual(IList<int>? a, IList<int>? b)
    {
        var setA = a is null ? new HashSet<int>() : new HashSet<int>(a);
        var setB = b is null ? new HashSet<int>() : new HashSet<int>(b);
        return setA.SetEquals(setB);
    }

    /// <summary>
    /// Overlays the rebuilt generation with persisted members the form
    /// did not change. For each persisted member: unmodeled keys are
    /// always carried over; authored keys are carried over only while
    /// their driving input group is unchanged — a dirty group takes the
    /// rebuilt value so switching repeat modes correctly drops stale
    /// members (e.g. `monthly_rule` when leaving monthly).
    /// </summary>
    private static JsonNode MergeGeneration(
        JsonElement rebuilt,
        JsonElement persisted,
        bool cadenceDirty,
        bool monthlyDirty,
        bool endDirty)
    {
        var node = JsonNode.Parse(rebuilt.GetRawText()) as JsonObject;
        if (node is null)
        {
            return JsonNode.Parse(rebuilt.GetRawText())!;
        }
        if (persisted.ValueKind != JsonValueKind.Object)
        {
            return node;
        }
        foreach (var member in persisted.EnumerateObject())
        {
            if (!AuthoredGenerationKeys.Contains(member.Name))
            {
                node[member.Name] = JsonNode.Parse(member.Value.GetRawText());
                continue;
            }
            var preserve = AnchoredGenerationKeys.Contains(member.Name)
                || (CadenceGenerationKeys.Contains(member.Name) && !cadenceDirty)
                || (MonthlyGenerationKeys.Contains(member.Name) && !monthlyDirty)
                || (EndGenerationKeys.Contains(member.Name) && !endDirty);
            if (preserve)
            {
                node[member.Name] = JsonNode.Parse(member.Value.GetRawText());
            }
        }
        return node;
    }

    private static long AuthoredDurationMs(CreateTileFormState state)
    {
        var minutes = ((state.WorkHours ?? 0) * 60) + (state.WorkMinutes ?? 0);
        return minutes > 0 ? minutes * MillisPerMinute : DefaultDurationMs;
    }

    private static JsonElement? BuildGeneration(
        CreateTileFormState state,
        DateTimeOffset startsAt,
        DateTimeOffset? endsAt,
        DateTimeOffset now)
    {
        var common = CommonFields(state, endsAt);
        return state.RepeatMode switch
        {
            CreateTileRepeatMode.Daily => JsonSerializer.SerializeToElement(
                RecurringNode(1, startsAt, DayMs, endsAt, common)),
            // Weekly repeats are a *daily* cadence filtered by the weekday
            // mask (core v1/02 §SourceGeneration: kind=1 advances by
            // `interval_ms` from `starts_at` and applies `weekday_mask` as a
            // local-date filter on top). A 7-day interval would pin every
            // candidate to the anchor's weekday, so the mask could never
            // match and the Source would materialize zero occurrences.
            CreateTileRepeatMode.Weekly => JsonSerializer.SerializeToElement(
                RecurringNode(1, startsAt, DayMs, endsAt, common)),
            CreateTileRepeatMode.Interval => IntervalGeneration(state, startsAt, common, endsAt),
            CreateTileRepeatMode.Monthly => MonthlyGeneration(state, startsAt, common, endsAt, now),
            _ => null,
        };
    }

    private static JsonObject RecurringNode(
        int kind,
        DateTimeOffset startsAt,
        long intervalMs,
        DateTimeOffset? endsAt,
        JsonObject common)
    {
        var node = new JsonObject
        {
            ["kind"] = kind,
            ["starts_at"] = FormatInstant(startsAt),
            ["interval_ms"] = intervalMs,
        };
        if (endsAt.HasValue)
        {
            node["ends_at"] = FormatInstant(endsAt.Value);
        }
        foreach (var (key, value) in common)
        {
            node[key] = value?.DeepClone();
        }
        return node;
    }

    private static JsonElement? IntervalGeneration(
        CreateTileFormState state,
        DateTimeOffset startsAt,
        JsonObject common,
        DateTimeOffset? endsAt)
    {
        var value = state.IntervalValue;
        var unit = state.IntervalUnit;
        if (!value.HasValue || value.Value <= 0 || string.IsNullOrEmpty(unit))
        {
            return null;
        }

        var intervalMs = unit switch
        {
            "min" => (long)value.Value * MillisPerMinute,
            "hour" => (long)value.Value * 60 * MillisPerMinute,
            "day" => (long)value.Value * DayMs,
            _ => 0L,
        };
        if (intervalMs <= 0)
        {
            return null;
        }

        return JsonSerializer.SerializeToElement(
            RecurringNode(1, startsAt, intervalMs, endsAt, common));
    }

    private static JsonElement? MonthlyGeneration(
        CreateTileFormState state,
        DateTimeOffset startsAt,
        JsonObject common,
        DateTimeOffset? endsAt,
        DateTimeOffset now)
    {
        var rule = BuildMonthlyRule(state, now);
        if (rule is null)
        {
            return null;
        }

        var node = new JsonObject
        {
            ["kind"] = 3,
            ["starts_at"] = FormatInstant(startsAt),
            ["monthly_rule"] = rule,
        };
        if (endsAt.HasValue)
        {
            node["ends_at"] = FormatInstant(endsAt.Value);
        }
        foreach (var (key, value) in common)
        {
            node[key] = value?.DeepClone();
        }
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>
    /// Shared optional generation fields (v1/02): weekday mask is only
    /// authored for weekly repeats; date range mirrors the lifecycle
    /// validity window when the detailed body enabled it.
    /// </summary>
    private static JsonObject CommonFields(CreateTileFormState state, DateTimeOffset? endsAt)
    {
        var node = new JsonObject
        {
            ["weekday_mask"] = state.RepeatMode == CreateTileRepeatMode.Weekly
                ? WeekdayMask(state.RecurrenceWeekdays)
                : null,
            ["date_range_start"] = state.RecurrenceValidFromEnabled
                ? DatePart(state.RecurrenceValidFromDate)
                : null,
            ["date_range_end"] = DatePart(endsAt),
            // `excluded_dates` is a non-nullable array in the schema —
            // emit an empty list rather than null.
            ["excluded_dates"] = new JsonArray(),
            ["offset_min"] = null,
        };
        return node;
    }

    /// <summary>
    /// Desktop weekday chips are Sunday-first (0=Sun..6=Sat); core
    /// v1/05 `weekday_mask` is bit0=Mon..bit6=Sun.
    /// </summary>
    private static int WeekdayMask(IList<int>? weekdays)
    {
        if (weekdays is null || weekdays.Count == 0)
        {
            return 0;
        }
        var mask = 0;
        foreach (var day in weekdays)
        {
            if (day < 0 || day > 6)
            {
                continue;
            }
            var bit = day == 0 ? 6 : day - 1;
            mask |= 1 << bit;
        }
        return mask & 0x7F;
    }

    /// <summary>
    /// `MonthlyRuleSchema`: kind 0 = by_day (day_of_month 1-31),
    /// kind 1 = by_weekday (week_of_month 1-5, ISO weekday 1-7).
    /// Desktop stores the weekday Sunday-first like the chips.
    /// </summary>
    private static JsonObject? BuildMonthlyRule(CreateTileFormState state, DateTimeOffset now)
    {
        if (state.MonthlyKind == CreateTileMonthlyKind.ByWeekday)
        {
            var week = state.MonthlyWeekOfMonth ?? 1;
            var weekdayIndex = state.MonthlyWeekday ?? 0;
            if (week < 1 || week > 5 || weekdayIndex < 0 || weekdayIndex > 6)
            {
                return null;
            }
            return new JsonObject
            {
                ["kind"] = 1,
                ["week_of_month"] = week,
                ["weekday"] = weekdayIndex == 0 ? 7 : weekdayIndex,
            };
        }

        // Fallback uses the caller-supplied instant so the mapping stays
        // deterministic under test instead of reading the wall clock.
        var day = state.MonthlyDayOfMonth ?? now.Day;
        day = Math.Clamp(day, 1, 31);
        return new JsonObject
        {
            ["kind"] = 0,
            ["day_of_month"] = day,
        };
    }

    /// <summary>
    /// `SourceWindow` offsets in milliseconds. Mirrors web
    /// `sourceWindow()`: a daily/window-with-duration time range becomes
    /// minute-of-day offsets; a single authored time-of-day anchors a
    /// duration-wide window at that time; otherwise the window is the
    /// authored duration itself. Duration-only recurring repeats keep
    /// the tight duration window (the 24h place-now window is a
    /// one-time-only path in web).
    /// </summary>
    private static JsonElement BuildWindow(CreateTileFormState state, long durationMs)
    {
        if (state.TimeModel == CreateTileTimeModel.DurationOnly)
        {
            return Window(0, DayMs);
        }

        var start = state.TimeOfDayStart;
        var end = state.TimeOfDayEnd;
        if (start.HasValue && end.HasValue && end.Value > start.Value)
        {
            return Window(
                (long)start.Value.TotalMinutes * MillisPerMinute,
                (long)end.Value.TotalMinutes * MillisPerMinute);
        }
        if (start.HasValue)
        {
            var startMs = (long)start.Value.TotalMinutes * MillisPerMinute;
            return Window(startMs, startMs + durationMs);
        }
        return Window(0, durationMs);
    }

    private static JsonElement Window(long startOffsetMs, long endOffsetMs)
        => JsonSerializer.SerializeToElement(new
        {
            start_offset_ms = startOffsetMs,
            end_offset_ms = endOffsetMs,
        });

    private static string? DatePart(DateTimeOffset? value)
        => value?.ToString("yyyy-MM-dd");

    private static string FormatInstant(DateTimeOffset instant)
        => instant.ToUniversalTime().ToString("O");
}
