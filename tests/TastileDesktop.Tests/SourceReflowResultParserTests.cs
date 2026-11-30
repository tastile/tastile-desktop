using TastileDesktop.Services;
using Xunit;

namespace TastileDesktop.Tests;

/// <summary>
/// Wire-contract tests for the reflow `aggregate_meta` parser
/// (desktop#80): placed counts and unplaced-occurrence reasons must
/// round-trip from the `CommandResponse` body.
/// </summary>
public sealed class SourceReflowResultParserTests
{
    [Fact]
    public void Parse_FullMeta_ReturnsCountsAndUnplaced()
    {
        const string body = """
        {
          "command_id": "c1",
          "received_at": "2026-11-30T00:00:00Z",
          "accepted_at": "2026-11-30T00:00:01Z",
          "aggregate": {"kind": 1, "id": "src-1"},
          "revision": 5,
          "result": {"kind": 0},
          "pending": [],
          "aggregate_meta": {
            "source_tile_id": "src-1",
            "occurrence_ids": ["o1", "o2", "o3"],
            "placement_ids": ["p1", "p2"],
            "unplaced_occurrences": [
              {
                "occurrence_id": "o4",
                "reason": 2,
                "required_duration_ms": 3600000,
                "available_duration_ms": 1800000,
                "blocked_at": "2026-12-01T10:00:00Z",
                "conflicting_source_tile_id": "src-9"
              }
            ]
          }
        }
        """;

        Assert.True(SourceReflowResultParser.TryParse(body, out var result, out var error), error);
        Assert.Equal(3, result!.OccurrenceCount);
        Assert.Equal(2, result.PlacementCount);
        var unplaced = Assert.Single(result.Unplaced);
        Assert.Equal("o4", unplaced.OccurrenceId);
        Assert.Equal(2, unplaced.Reason);
        Assert.Equal(3_600_000L, unplaced.RequiredDurationMs);
        Assert.Equal(1_800_000L, unplaced.AvailableDurationMs);
        Assert.Equal("src-9", unplaced.ConflictingSourceTileId);
    }

    [Fact]
    public void Parse_NoUnplaced_ReturnsEmptyList()
    {
        const string body = """
        {"aggregate_meta": {"occurrence_ids": ["o1"], "placement_ids": ["p1"]}}
        """;

        Assert.True(SourceReflowResultParser.TryParse(body, out var result, out _));
        Assert.Equal(1, result!.OccurrenceCount);
        Assert.Empty(result.Unplaced);
    }

    [Fact]
    public void Parse_MissingMeta_ReturnsFalse()
    {
        Assert.False(SourceReflowResultParser.TryParse(
            """{"command_id":"c1","result":{"kind":0}}""",
            out var result,
            out var errorKey));
        Assert.Null(result);
        Assert.Equal("ReflowSource_EmptyResponse", errorKey);
    }

    [Fact]
    public void Parse_InvalidJson_ReturnsFalse()
    {
        Assert.False(SourceReflowResultParser.TryParse("not json", out _, out var errorKey));
        Assert.Equal("ReflowSource_EmptyResponse", errorKey);
    }

    [Fact]
    public void Parse_NullBody_ReturnsFalse()
    {
        Assert.False(SourceReflowResultParser.TryParse(null, out _, out var errorKey));
        Assert.Equal("ReflowSource_EmptyResponse", errorKey);
    }
}
