using System.Text.Json;
using TastileDesktop.Models;
using TastileDesktop.Services;

namespace TastileDesktop.Tests;

public sealed class CreateTileSourceMapperTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static CreateTileFormState RecurringState(CreateTileRepeatMode mode) => new()
    {
        Title = "Standup prep",
        ObjectiveMode = "recurring",
        RepeatMode = mode,
        WorkHours = 0,
        WorkMinutes = 45,
    };

    private static JsonElement Serialize(object value)
        => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void NonRecurringObjective_IsRejected()
    {
        var state = new CreateTileFormState
        {
            Title = "Once",
            ObjectiveMode = "finish_once",
            RepeatMode = CreateTileRepeatMode.Daily,
        };

        var ok = CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_RecurringUnsupported", errorKey);
    }

    [Fact]
    public void Daily_EmitsKind1Recurring_WithDayInterval()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.TimeOfDayStart = TimeSpan.FromHours(9);
        state.TimeOfDayEnd = TimeSpan.FromHours(10);
        state.RecurringEndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var schedule = Serialize(payload!.Schedule);
        var generation = schedule.GetProperty("generation");
        Assert.Equal(1, generation.GetProperty("kind").GetInt32());
        Assert.Equal(86_400_000L, generation.GetProperty("interval_ms").GetInt64());
        Assert.True(generation.TryGetProperty("ends_at", out _));
        Assert.Equal(JsonValueKind.Null, generation.GetProperty("weekday_mask").ValueKind);

        var window = schedule.GetProperty("window");
        Assert.Equal(9L * 60 * 60 * 1000, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(10L * 60 * 60 * 1000, window.GetProperty("end_offset_ms").GetInt64());

        Assert.Equal(45L * 60 * 1000, schedule.GetProperty("required_duration_ms").GetInt64());
        Assert.Equal(0, schedule.GetProperty("priority").GetInt32());
        Assert.Equal(0, schedule.GetProperty("split_policy").GetProperty("kind").GetInt32());
    }

    [Fact]
    public void Weekly_ConvertsSundayFirstWeekdays_ToCoreMask()
    {
        var state = RecurringState(CreateTileRepeatMode.Weekly);
        // UI order is Sunday-first: 0=Sun, 1=Mon, 6=Sat.
        // Core mask is bit0=Mon .. bit6=Sun → Sun+Mon = bits 6 and 0 = 0b1000001.
        state.RecurrenceWeekdays = new List<int> { 0, 1 };

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var generation = Serialize(payload!.Schedule).GetProperty("generation");
        // Weekly is a daily cadence plus a weekday filter (core v1/02):
        // a 7-day interval would pin every candidate to the anchor's
        // weekday and the mask could never match.
        Assert.Equal(86_400_000L, generation.GetProperty("interval_ms").GetInt64());
        Assert.Equal(0b1000001, generation.GetProperty("weekday_mask").GetInt32());
    }

    [Fact]
    public void Interval_UsesAuthoredValueAndUnit()
    {
        var state = RecurringState(CreateTileRepeatMode.Interval);
        state.IntervalValue = 90;
        state.IntervalUnit = "min";
        state.TimeOfDayStart = TimeSpan.FromHours(8);
        state.TimeOfDayEnd = null;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var schedule = Serialize(payload!.Schedule);
        var generation = schedule.GetProperty("generation");
        Assert.Equal(1, generation.GetProperty("kind").GetInt32());
        Assert.Equal(90L * 60 * 1000, generation.GetProperty("interval_ms").GetInt64());

        // Single time-of-day anchors a duration-wide window at that time.
        var window = schedule.GetProperty("window");
        var durationMs = schedule.GetProperty("required_duration_ms").GetInt64();
        Assert.Equal(8L * 60 * 60 * 1000, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(8L * 60 * 60 * 1000 + durationMs, window.GetProperty("end_offset_ms").GetInt64());
    }

    [Fact]
    public void Interval_MissingValue_IsRejected()
    {
        var state = RecurringState(CreateTileRepeatMode.Interval);
        state.IntervalValue = null;
        state.IntervalUnit = "min";

        var ok = CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_RecurringUnsupported", errorKey);
    }

    [Fact]
    public void Monthly_ByDay_EmitsKind3_WithDayOfMonth()
    {
        var state = RecurringState(CreateTileRepeatMode.Monthly);
        state.MonthlyKind = CreateTileMonthlyKind.ByDay;
        state.MonthlyDayOfMonth = 15;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var generation = Serialize(payload!.Schedule).GetProperty("generation");
        Assert.Equal(3, generation.GetProperty("kind").GetInt32());
        var rule = generation.GetProperty("monthly_rule");
        Assert.Equal(0, rule.GetProperty("kind").GetInt32());
        Assert.Equal(15, rule.GetProperty("day_of_month").GetInt32());
    }

    [Fact]
    public void Monthly_ByWeekday_ConvertsSundayFirst_ToIsoWeekday()
    {
        var state = RecurringState(CreateTileRepeatMode.Monthly);
        state.MonthlyKind = CreateTileMonthlyKind.ByWeekday;
        state.MonthlyWeekOfMonth = 5;
        state.MonthlyWeekday = 0; // Sunday-first index 0 = Sunday → ISO 7.

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var rule = Serialize(payload!.Schedule).GetProperty("generation").GetProperty("monthly_rule");
        Assert.Equal(1, rule.GetProperty("kind").GetInt32());
        Assert.Equal(5, rule.GetProperty("week_of_month").GetInt32());
        Assert.Equal(7, rule.GetProperty("weekday").GetInt32());
    }

    [Fact]
    public void DurationOnly_UsesFullDayWindow()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.TimeModel = CreateTileTimeModel.DurationOnly;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var window = Serialize(payload!.Schedule).GetProperty("window");
        Assert.Equal(0L, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(86_400_000L, window.GetProperty("end_offset_ms").GetInt64());
    }

    [Fact]
    public void NoAuthoredDuration_FallsBackToThirtyMinutes()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.WorkHours = null;
        state.WorkMinutes = null;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        Assert.Equal(30L * 60 * 1000,
            Serialize(payload!.Schedule).GetProperty("required_duration_ms").GetInt64());
    }

    [Fact]
    public void Payload_CarriesTilePlanHorizonAndEmptyFlows()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.Description = "desc";
        state.ColorHex = "#5e6ad2";

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        Assert.Equal("Standup prep", payload!.Tile.Title);
        Assert.Equal("desc", payload.Tile.Description);
        Assert.Equal("#5e6ad2", payload.Tile.Color);
        Assert.Equal(0, payload.Plan.Role);
        Assert.Equal(JsonValueKind.Array, payload.Flows.ValueKind);
        Assert.Equal(0, payload.Flows.GetArrayLength());

        var horizon = Serialize(payload.Horizon);
        Assert.Equal(Now.ToUniversalTime().ToString("O"), horizon.GetProperty("start").GetString());
        var end = DateTimeOffset.Parse(horizon.GetProperty("end").GetString()!);
        Assert.Equal(Now.AddDays(30), end);
    }

    [Fact]
    public void ValidFrom_SeedsStartsAt_AndDateRange()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        var validFrom = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        state.RecurrenceValidFromEnabled = true;
        state.RecurrenceValidFromDate = validFrom;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var generation = Serialize(payload!.Schedule).GetProperty("generation");
        Assert.Equal(validFrom.ToUniversalTime().ToString("O"), generation.GetProperty("starts_at").GetString());
        Assert.Equal("2026-12-01", generation.GetProperty("date_range_start").GetString());
    }

    [Fact]
    public void StartsAt_IsDayAlignedToNowOffsetDate()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var generation = Serialize(payload!.Schedule).GetProperty("generation");
        // `now` is 2026-11-24T12:00Z; the recurring anchor must be the
        // date's midnight in `now`'s offset so minute-of-day window
        // offsets land on the authored wall-clock time (desktop#88).
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero).ToUniversalTime().ToString("O"), generation.GetProperty("starts_at").GetString());
    }

    [Fact]
    public void StartsAt_ValidFromKeepsLocalDateAtMidnight()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.RecurrenceValidFromEnabled = true;
        state.RecurrenceValidFromDate = new DateTimeOffset(2026, 12, 5, 15, 30, 0, TimeSpan.Zero);

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var generation = Serialize(payload!.Schedule).GetProperty("generation");
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero).ToUniversalTime().ToString("O"), generation.GetProperty("starts_at").GetString());
    }

    [Fact]
    public void Memo_FoldsIntoDescription_WhenDescriptionEmpty()
    {
        // The recurring form has no description input — the memo is the
        // only free text, and the source-tile wire has a single
        // `description` slot (web quick-create parity, desktop#80).
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.Memo = "  bring the draft  ";

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        Assert.Equal("bring the draft", payload!.Tile.Description);
    }

    [Fact]
    public void MemoAndDescription_BothSet_IsRejected()
    {
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.Description = "desc";
        state.Memo = "memo";

        var ok = CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_ValidationMemoDescriptionConflict", errorKey);
    }

    [Fact]
    public void TimeOfDay_EndNotAfterStart_IsRejected()
    {
        // Without this guard BuildWindow would silently collapse the
        // range to an anchor window at the start time.
        var state = RecurringState(CreateTileRepeatMode.Daily);
        state.TimeOfDayStart = TimeSpan.FromHours(10);
        state.TimeOfDayEnd = TimeSpan.FromHours(9);

        var ok = CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_ValidationRecurrenceEndAfterStart", errorKey);
    }

    [Fact]
    public void WindowWithDuration_Weekly_EmitsRangeWindow()
    {
        // The window-with-duration time model authors a start/end pair
        // for every cadence — the recurring body shows both rows so the
        // window end reaches the payload instead of collapsing to an
        // anchor window (desktop#80).
        var state = RecurringState(CreateTileRepeatMode.Weekly);
        state.TimeModel = CreateTileTimeModel.WindowWithDuration;
        state.RecurrenceWeekdays = new List<int> { 1, 3, 5 };
        state.TimeOfDayStart = TimeSpan.FromHours(9);
        state.TimeOfDayEnd = TimeSpan.FromHours(17);

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var schedule = Serialize(payload!.Schedule);
        var window = schedule.GetProperty("window");
        Assert.Equal(9L * 60 * 60 * 1000, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(17L * 60 * 60 * 1000, window.GetProperty("end_offset_ms").GetInt64());
        var generation = schedule.GetProperty("generation");
        Assert.Equal(1, generation.GetProperty("kind").GetInt32());
        // Mon/Wed/Fri -> core bits 0/2/4.
        Assert.Equal(0b10101, generation.GetProperty("weekday_mask").GetInt32());
    }

    [Fact]
    public void Monthly_ByDay_MissingDay_DefaultsFromNow()
    {
        var state = RecurringState(CreateTileRepeatMode.Monthly);
        state.MonthlyKind = CreateTileMonthlyKind.ByDay;
        state.MonthlyDayOfMonth = null;

        Assert.True(CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out _));

        var rule = Serialize(payload!.Schedule).GetProperty("generation")
            .GetProperty("monthly_rule");
        Assert.Equal(0, rule.GetProperty("kind").GetInt32());
        Assert.Equal(Now.Day, rule.GetProperty("day_of_month").GetInt32());
    }
}

public sealed class CreateTileSourceMapperUpdateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private const string DetailJson = """
    {
      "source": {
        "source_tile_id": "src-1",
        "revision": 7,
        "schedule": {
          "required_duration_ms": 900000,
          "generation": {"kind": 1, "starts_at": "2026-11-01T00:00:00Z", "interval_ms": 86400000, "excluded_dates": ["2026-11-20"], "offset_min": 540},
          "window": {"start_offset_ms": 0, "end_offset_ms": 900000},
          "split_policy": {"kind": 1, "min_segment_ms": 600000},
          "priority": 5,
          "scope_window": "019f7655-35b5-7a98-9480-003855af3400",
          "active_condition": "019f7655-35b5-7a98-9480-003855af3500",
          "future_unknown_member": {"keep": true}
        }
      },
      "definition": {
        "tile": {"title": "Old title", "description": "old desc", "color": "#111111", "icon": "star", "external_id": "ext-1"},
        "plan": {"role": 2, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []}, "planning": {"placement_rules": [], "nesting_rules": []}, "metrics": [{"id": "m1"}], "decisions": [], "references": []},
        "flows": [{"flow": "keep-me"}],
        "relations": [{"rel": "keep-me-too"}],
        "source_client_local_id": "local-9"
      }
    }
    """;

    private static JsonElement Detail() => JsonDocument.Parse(DetailJson).RootElement.Clone();

    private static CreateTileFormState State() => new()
    {
        Title = "New title",
        Description = "new desc",
        ObjectiveMode = "recurring",
        RepeatMode = CreateTileRepeatMode.Daily,
        WorkMinutes = 30,
        ColorHex = "#5e6ad2",
    };

    [Fact]
    public void Update_PreservesUnauthoredFields_FromReadback()
    {
        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            State(), Now, Detail(), null, out var payload, out var revision, out var sourceId, out _));

        Assert.Equal(7, revision);
        Assert.Equal("src-1", sourceId);

        var wire = JsonSerializer.SerializeToElement(payload!);
        var tile = wire.GetProperty("tile");
        Assert.Equal("New title", tile.GetProperty("title").GetString());
        Assert.Equal("new desc", tile.GetProperty("description").GetString());
        Assert.Equal("#5e6ad2", tile.GetProperty("color").GetString());
        // Untouched tile fields survive the full replacement.
        Assert.Equal("star", tile.GetProperty("icon").GetString());
        Assert.Equal("ext-1", tile.GetProperty("external_id").GetString());

        // Plan internals the form does not author are preserved verbatim.
        var plan = wire.GetProperty("plan");
        Assert.Equal(2, plan.GetProperty("role").GetInt32());
        Assert.Single(plan.GetProperty("metrics").EnumerateArray());
        Assert.Single(wire.GetProperty("flows").EnumerateArray());
        Assert.Single(wire.GetProperty("relations").EnumerateArray());
        Assert.Equal("local-9", wire.GetProperty("source_client_local_id").GetString());

        // Schedule: form-authored sections rebuilt, preserved fields kept.
        var schedule = wire.GetProperty("schedule");
        Assert.Equal(1, schedule.GetProperty("generation").GetProperty("kind").GetInt32());
        Assert.Equal(1, schedule.GetProperty("split_policy").GetProperty("kind").GetInt32());
        Assert.Equal(600000L, schedule.GetProperty("split_policy").GetProperty("min_segment_ms").GetInt64());
        Assert.Equal(5, schedule.GetProperty("priority").GetInt32());
        Assert.Equal(30L * 60 * 1000, schedule.GetProperty("required_duration_ms").GetInt64());

        // Members the form cannot express survive the full replacement:
        // scope references (core#607), generation-level excluded dates /
        // offset, and unknown keys core may add later (desktop#80).
        Assert.Equal("019f7655-35b5-7a98-9480-003855af3400",
            schedule.GetProperty("scope_window").GetString());
        Assert.Equal("019f7655-35b5-7a98-9480-003855af3500",
            schedule.GetProperty("active_condition").GetString());
        Assert.True(schedule.GetProperty("future_unknown_member").GetProperty("keep").GetBoolean());
        var generation = schedule.GetProperty("generation");
        Assert.Equal("2026-11-20", generation.GetProperty("excluded_dates")[0].GetString());
        Assert.Equal(540, generation.GetProperty("offset_min").GetInt32());
    }

    [Fact]
    public void Update_DropsStaleAuthoredGenerationKeys_WhenModeChanges()
    {
        // Persisted monthly source edited back to a daily repeat: the
        // rebuilt generation must not carry a stale monthly_rule.
        var detail = JsonDocument.Parse("""
        {
          "source": {
            "source_tile_id": "src-1",
            "revision": 3,
            "schedule": {
              "required_duration_ms": 900000,
              "generation": {"kind": 3, "starts_at": "2026-11-01T00:00:00Z",
                "monthly_rule": {"kind": 0, "day_of_month": 15},
                "excluded_dates": ["2026-12-25"], "offset_min": null},
              "window": {"start_offset_ms": 0, "end_offset_ms": 900000},
              "split_policy": {"kind": 0},
              "priority": 0
            }
          },
          "definition": {
            "tile": {"title": "Old", "description": null, "color": null, "icon": null, "external_id": null},
            "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                     "planning": {"placement_rules": [], "nesting_rules": []},
                     "metrics": [], "decisions": [], "references": []}
          }
        }
        """).RootElement.Clone();

        var state = State();
        state.RepeatMode = CreateTileRepeatMode.Daily;

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, detail, null, out var payload, out _, out _, out _));

        var generation = JsonSerializer.SerializeToElement(payload!).GetProperty("schedule")
            .GetProperty("generation");
        Assert.Equal(1, generation.GetProperty("kind").GetInt32());
        Assert.False(generation.TryGetProperty("monthly_rule", out _));
        Assert.Equal("2026-12-25", generation.GetProperty("excluded_dates")[0].GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Update_RejectsGenerationKindsTheFormCannotExpress(int kind)
    {
        // kind 0 = one-time `at`, kind 2 = demand-driven condition. The
        // recurring form cannot represent either; rebuilding would
        // silently change the source semantics (desktop#80).
        var detail = JsonDocument.Parse($$"""
        {
          "source": {
            "source_tile_id": "src-1",
            "revision": 3,
            "schedule": {
              "required_duration_ms": 900000,
              "generation": {"kind": {{kind}}, "starts_at": "2026-11-01T00:00:00Z"},
              "window": {"start_offset_ms": 0, "end_offset_ms": 900000},
              "split_policy": {"kind": 0},
              "priority": 0
            }
          },
          "definition": {
            "tile": {"title": "Old", "description": null, "color": null, "icon": null, "external_id": null},
            "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                     "planning": {"placement_rules": [], "nesting_rules": []},
                     "metrics": [], "decisions": [], "references": []}
          }
        }
        """).RootElement.Clone();

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            State(), Now, detail, null, out var payload, out _, out _, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_SourceScheduleUnsupported", errorKey);
    }

    [Fact]
    public void Update_MissingSchedule_IsRejected()
    {
        // Without the persisted schedule the merge cannot preserve
        // unmodeled members; refuse instead of rewriting with defaults.
        var detail = JsonDocument.Parse("""
        {
          "source": {"source_tile_id": "src-1", "revision": 3},
          "definition": {
            "tile": {"title": "Old", "description": null, "color": null, "icon": null, "external_id": null},
            "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                     "planning": {"placement_rules": [], "nesting_rules": []},
                     "metrics": [], "decisions": [], "references": []}
          }
        }
        """).RootElement.Clone();

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            State(), Now, detail, null, out var payload, out _, out _, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_SourceReadbackMissing", errorKey);
    }

    [Fact]
    public void Update_MissingDefinition_IsRejected()
    {
        var detail = JsonDocument.Parse("""{"source":{"revision":1,"source_tile_id":"s"}}""").RootElement.Clone();

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            State(), Now, detail, null, out var payload, out _, out _, out var errorKey);

        Assert.False(ok);
        Assert.Null(payload);
        Assert.Equal("CreateTile_SourceReadbackMissing", errorKey);
    }

    [Fact]
    public void Update_NonRecurringObjective_IsRejected()
    {
        var state = State();
        state.ObjectiveMode = "finish_once";

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, Detail(), null, out _, out _, out _, out var errorKey);

        Assert.False(ok);
        Assert.Equal("CreateTile_RecurringUnsupported", errorKey);
    }
}

/// <summary>
/// The create payload must satisfy core's command contract: `relations` is
/// a sequence, so the mapper has to emit an array. Sending `null` is
/// rejected by core with HTTP 422 "invalid type: null, expected a
/// sequence" (observed against the live permanent backend, root#155 B3).
/// </summary>
public sealed class CreateTileSourceMapperRelationsWireTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreatePayload_SendsRelationsAsArray()
    {
        var state = new CreateTileFormState
        {
            Title = "Standup",
            ObjectiveMode = "recurring",
            RepeatMode = CreateTileRepeatMode.Weekly,
            RecurrenceWeekdays = new List<int> { 1, 3, 5 },
            TimeOfDayStart = new TimeSpan(10, 0, 0),
            TimeOfDayEnd = new TimeSpan(10, 30, 0),
        };

        var ok = CreateTileSourceMapper.TryBuildPayload(state, Now, out var payload, out var errorKey);

        Assert.True(ok, errorKey);
        var json = JsonSerializer.SerializeToElement(payload);
        Assert.Equal(JsonValueKind.Array, json.GetProperty("relations").ValueKind);
        Assert.Empty(json.GetProperty("relations").EnumerateArray());
    }

    [Fact]
    public void UpdatePayload_WithoutRelations_SendsEmptyArray()
    {
        var state = new CreateTileFormState
        {
            Title = "Standup",
            ObjectiveMode = "recurring",
            RepeatMode = CreateTileRepeatMode.Weekly,
            RecurrenceWeekdays = new List<int> { 1 },
            TimeOfDayStart = new TimeSpan(10, 0, 0),
            TimeOfDayEnd = new TimeSpan(10, 30, 0),
        };

        // A read-back without a relations member must still produce an array.
        var detail = JsonSerializer.Deserialize<JsonElement>(
            """
            {
              "definition": {
                "tile": {"title":"Standup","description":null,"color":null,"icon":null,"external_id":null},
                "plan": {"role":0,"completion":{"root":{"All":[]},"time_requirements":[],"tasks":[]},
                         "planning":{"placement_rules":[],"nesting_rules":[]},
                         "metrics":[],"decisions":[],"references":[]},
                "flows": []
              },
              "source": {"source_tile_id":"01a22331-94e4-7502-b648-82c038ac6044","revision":3,
                "schedule": {"required_duration_ms": 900000,
                  "generation": {"kind": 1, "starts_at": "2026-11-01T00:00:00Z", "interval_ms": 86400000},
                  "window": {"start_offset_ms": 0, "end_offset_ms": 900000},
                  "split_policy": {"kind": 0}, "priority": 0}}
            }
            """);

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, detail, null, out var payload, out var expectedRevision, out var sourceTileId, out var errorKey);

        Assert.True(ok, errorKey);
        Assert.Equal(3, expectedRevision);
        Assert.Equal("01a22331-94e4-7502-b648-82c038ac6044", sourceTileId);
        var json = JsonSerializer.SerializeToElement(payload);
        Assert.Equal(JsonValueKind.Array, json.GetProperty("relations").ValueKind);
    }
}

/// <summary>
/// Hydration (detail read-back -> form state) and the dirty-field
/// preservation contract of the §17 update path (desktop#80).
/// </summary>
public sealed class CreateTileSourceHydratorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private const string WeeklyDetailJson = """
    {
      "source": {
        "source_tile_id": "src-1",
        "revision": 4,
        "schedule": {
          "required_duration_ms": 1800000,
          "generation": {
            "kind": 1,
            "starts_at": "2026-11-01T00:00:00Z",
            "interval_ms": 86400000,
            "weekday_mask": 42,
            "ends_at": "2026-12-31T15:00:00Z",
            "excluded_dates": ["2026-12-25"],
            "offset_min": 540
          },
          "window": {"start_offset_ms": 36000000, "end_offset_ms": 39600000},
          "split_policy": {"kind": 0},
          "priority": 2
        }
      },
      "definition": {
        "tile": {"title": "Weekly sync", "description": "sync desc", "color": "#ff0000", "icon": null, "external_id": null},
        "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                 "planning": {"placement_rules": [], "nesting_rules": []},
                 "metrics": [], "decisions": [], "references": []},
        "flows": [],
        "relations": []
      }
    }
    """;

    private static JsonElement Detail() => JsonDocument.Parse(WeeklyDetailJson).RootElement.Clone();

    [Fact]
    public void Hydrate_WeeklySource_MapsMaskWeekdaysTimesAndDuration()
    {
        var state = new CreateTileFormState();

        Assert.True(CreateTileSourceHydrator.TryHydrateState(Detail(), state, out var errorKey), errorKey);

        Assert.Equal("Weekly sync", state.Title);
        Assert.Equal("sync desc", state.Description);
        Assert.Equal("#ff0000", state.ColorHex);
        Assert.Equal("recurring", state.ObjectiveMode);
        Assert.Equal(CreateTileRepeatMode.Weekly, state.RepeatMode);
        // mask 42 = bits 1,3,5 -> ISO Tue/Thu/Sat -> UI Mon-first indexes 1,3,5.
        Assert.Equal(new List<int> { 1, 3, 5 }, state.RecurrenceWeekdays);
        Assert.Equal(30, state.WorkMinutes);
        Assert.Equal(new TimeSpan(10, 0, 0), state.TimeOfDayStart);
        Assert.Equal(new TimeSpan(11, 0, 0), state.TimeOfDayEnd);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero), state.RecurringEndDate);
        Assert.True(state.RecurrenceValidFromEnabled);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), state.RecurrenceValidFromDate);
    }

    [Fact]
    public void Hydrate_Kind0_IsUnsupported()
    {
        var detail = JsonDocument.Parse("""
        {
          "source": {"source_tile_id": "s", "revision": 1,
            "schedule": {"required_duration_ms": 60000,
              "generation": {"kind": 0, "at": "2026-11-30T10:00:00Z"},
              "window": {"start_offset_ms": 0, "end_offset_ms": 60000},
              "split_policy": {"kind": 0}, "priority": 0}},
          "definition": {"tile": {"title": "t", "description": null, "color": null, "icon": null, "external_id": null},
            "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                     "planning": {"placement_rules": [], "nesting_rules": []},
                     "metrics": [], "decisions": [], "references": []}}
        }
        """).RootElement.Clone();

        var ok = CreateTileSourceHydrator.TryHydrateState(detail, new CreateTileFormState(), out var errorKey);

        Assert.False(ok);
        Assert.Equal("CreateTile_SourceScheduleUnsupported", errorKey);
    }

    [Fact]
    public void Update_NoOpSave_PreservesUnmodeledAndUnchangedMembers()
    {
        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(Detail(), state, out _));

        // Simulate the recurring body's WriteState normalization for a
        // non-daily mode: the single time anchor survives, the range end
        // does not. The production baseline is captured after WriteState,
        // so it already carries the normalized null end.
        state.TimeOfDayEnd = null;
        var baseline = state.ToDraft();

        state.Title = "Renamed sync";

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, Detail(), baseline, out var payload, out _, out _, out var errorKey), errorKey);

        var wire = JsonSerializer.SerializeToElement(payload!);
        var schedule = wire.GetProperty("schedule");
        var generation = schedule.GetProperty("generation");
        // Unmodeled members survive verbatim.
        Assert.Equal(540, generation.GetProperty("offset_min").GetInt32());
        Assert.Equal("2026-12-25", generation.GetProperty("excluded_dates")[0].GetString());
        // Anchored members the form cannot edit are preserved exactly,
        // including the non-midnight ends_at instant.
        Assert.Equal("2026-11-01T00:00:00Z", generation.GetProperty("starts_at").GetString());
        Assert.Equal("2026-12-31T15:00:00Z", generation.GetProperty("ends_at").GetString());
        // Cadence inputs unchanged -> persisted cadence members kept.
        Assert.Equal(42, generation.GetProperty("weekday_mask").GetInt32());
        Assert.Equal(86_400_000L, generation.GetProperty("interval_ms").GetInt64());
        // Window inputs unchanged -> the persisted range window survives
        // even though the non-daily form cannot re-author its end.
        var window = schedule.GetProperty("window");
        Assert.Equal(36_000_000L, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(39_600_000L, window.GetProperty("end_offset_ms").GetInt64());
        // Untouched schedule scalars keep persisted values.
        Assert.Equal(1_800_000L, schedule.GetProperty("required_duration_ms").GetInt64());
        Assert.Equal(2, schedule.GetProperty("priority").GetInt32());
        Assert.Equal("Renamed sync", wire.GetProperty("tile").GetProperty("title").GetString());
    }

    [Fact]
    public void Update_RepeatUntilChange_RebuildsOnlyEndMembers()
    {
        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(Detail(), state, out _));
        var baseline = state.ToDraft();

        state.RecurringEndDate = new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, Detail(), baseline, out var payload, out _, out _, out _));

        var generation = JsonSerializer.SerializeToElement(payload!).GetProperty("schedule")
            .GetProperty("generation");
        // ends_at rebuilt from the new repeat-until date...
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero)
            .ToUniversalTime().ToString("O"), generation.GetProperty("ends_at").GetString());
        Assert.Equal("2027-01-31", generation.GetProperty("date_range_end").GetString());
        // ...while cadence/window/duration stay persisted.
        Assert.Equal(42, generation.GetProperty("weekday_mask").GetInt32());
        Assert.Equal("2026-11-01T00:00:00Z", generation.GetProperty("starts_at").GetString());
        var schedule = JsonSerializer.SerializeToElement(payload!).GetProperty("schedule");
        Assert.Equal(39_600_000L, schedule.GetProperty("window").GetProperty("end_offset_ms").GetInt64());
        Assert.Equal(1_800_000L, schedule.GetProperty("required_duration_ms").GetInt64());
    }

    [Fact]
    public void Update_DurationChange_PreservesRangeWindow()
    {
        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(Detail(), state, out _));
        state.TimeOfDayEnd = null;
        var baseline = state.ToDraft();

        // The fixture window (10:00-11:00) is a fixed range, not
        // duration-derived — a duration edit must not collapse it.
        state.WorkMinutes = 45;

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, Detail(), baseline, out var payload, out _, out _, out _));

        var wire = JsonSerializer.SerializeToElement(payload!);
        var schedule = wire.GetProperty("schedule");
        Assert.Equal(2_700_000L, schedule.GetProperty("required_duration_ms").GetInt64());
        var window = schedule.GetProperty("window");
        Assert.Equal(36_000_000L, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(39_600_000L, window.GetProperty("end_offset_ms").GetInt64());
    }

    [Fact]
    public void Update_DurationChange_MovesAnchorWindowEnd()
    {
        // Anchor window: end = start + duration (span == duration), so a
        // duration edit moves only the end and keeps the persisted
        // start offset verbatim.
        var detail = JsonDocument.Parse(
            WeeklyDetailJson.Replace("\"end_offset_ms\": 39600000", "\"end_offset_ms\": 37800000"))
            .RootElement.Clone();
        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(detail, state, out _));
        var baseline = state.ToDraft();

        state.WorkMinutes = 45;

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, detail, baseline, out var payload, out _, out _, out _));

        var wire = JsonSerializer.SerializeToElement(payload!);
        var schedule = wire.GetProperty("schedule");
        Assert.Equal(2_700_000L, schedule.GetProperty("required_duration_ms").GetInt64());
        var window = schedule.GetProperty("window");
        Assert.Equal(36_000_000L, window.GetProperty("start_offset_ms").GetInt64());
        Assert.Equal(38_700_000L, window.GetProperty("end_offset_ms").GetInt64());
    }

    [Fact]
    public void Update_CadenceChange_RebuildsCadenceAndDropsStaleMembers()
    {
        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(Detail(), state, out _));
        var baseline = state.ToDraft();

        // Weekly -> daily: cadence group is dirty, monthly/end groups clean.
        state.RepeatMode = CreateTileRepeatMode.Daily;
        state.RecurrenceWeekdays = null;

        Assert.True(CreateTileSourceMapper.TryBuildUpdatePayload(
            state, Now, Detail(), baseline, out var payload, out _, out _, out _));

        var generation = JsonSerializer.SerializeToElement(payload!).GetProperty("schedule")
            .GetProperty("generation");
        Assert.Equal(1, generation.GetProperty("kind").GetInt32());
        Assert.Equal(86_400_000L, generation.GetProperty("interval_ms").GetInt64());
        // weekday_mask rebuilt for daily (null) instead of keeping 42.
        Assert.Equal(JsonValueKind.Null, generation.GetProperty("weekday_mask").ValueKind);
        // Unchanged groups still preserved.
        Assert.Equal("2026-12-31T15:00:00Z", generation.GetProperty("ends_at").GetString());
        Assert.Equal(540, generation.GetProperty("offset_min").GetInt32());
    }

    [Fact]
    public void Hydrate_MonthlyByWeekday_RoundTripsIsoWeekday()
    {
        var detail = JsonDocument.Parse("""
        {
          "source": {"source_tile_id": "s", "revision": 2,
            "schedule": {"required_duration_ms": 3600000,
              "generation": {"kind": 3, "starts_at": "2026-11-01T00:00:00Z",
                "monthly_rule": {"kind": 1, "week_of_month": 2, "weekday": 7}},
              "window": {"start_offset_ms": 0, "end_offset_ms": 3600000},
              "split_policy": {"kind": 0}, "priority": 0}},
          "definition": {"tile": {"title": "t", "description": null, "color": null, "icon": null, "external_id": null},
            "plan": {"role": 0, "completion": {"root": {"All": []}, "time_requirements": [], "tasks": []},
                     "planning": {"placement_rules": [], "nesting_rules": []},
                     "metrics": [], "decisions": [], "references": []}}
        }
        """).RootElement.Clone();

        var state = new CreateTileFormState();
        Assert.True(CreateTileSourceHydrator.TryHydrateState(detail, state, out var errorKey), errorKey);

        Assert.Equal(CreateTileRepeatMode.Monthly, state.RepeatMode);
        Assert.Equal(CreateTileMonthlyKind.ByWeekday, state.MonthlyKind);
        Assert.Equal(2, state.MonthlyWeekOfMonth);
        Assert.Equal(0, state.MonthlyWeekday); // ISO 7 (Sunday) -> UI index 0.
    }
}
