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
        Assert.Equal(604_800_000L, generation.GetProperty("interval_ms").GetInt64());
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
          "generation": {"kind": 1, "starts_at": "2026-11-01T00:00:00Z", "interval_ms": 86400000},
          "window": {"start_offset_ms": 0, "end_offset_ms": 900000},
          "split_policy": {"kind": 1, "min_segment_ms": 600000},
          "priority": 5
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
            State(), Now, Detail(), out var payload, out var revision, out var sourceId, out _));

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
        Assert.Equal(1_800_000L, schedule.GetProperty("split_policy").GetProperty("kind").GetInt32());
        Assert.Equal(600000L, schedule.GetProperty("split_policy").GetProperty("min_segment_ms").GetInt64());
        Assert.Equal(5, schedule.GetProperty("priority").GetInt32());
        Assert.Equal(30L * 60 * 1000, schedule.GetProperty("required_duration_ms").GetInt64());
    }

    [Fact]
    public void Update_MissingDefinition_IsRejected()
    {
        var detail = JsonDocument.Parse("""{"source":{"revision":1,"source_tile_id":"s"}}""").RootElement.Clone();

        var ok = CreateTileSourceMapper.TryBuildUpdatePayload(
            State(), Now, detail, out var payload, out _, out _, out var errorKey);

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
            state, Now, Detail(), out _, out _, out _, out var errorKey);

        Assert.False(ok);
        Assert.Equal("CreateTile_RecurringUnsupported", errorKey);
    }
}
