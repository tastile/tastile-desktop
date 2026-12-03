using TastileDesktop.Models;
using TastileDesktop.Services;

namespace TastileDesktop.Tests;

public sealed class TileHashResolverTests
{
    private static V1TileListItem NewTile(string id, string? projected)
    {
        return new V1TileListItem(
            Id: id,
            PlanId: null,
            Title: "Tile " + id,
            Lifecycle: 0,
            NextAction: null,
            DoneDefinition: null,
            WorkedMinutes: 0,
            BreakMinutes: 0,
            Labels: null,
            ObjectiveMode: 0,
            TargetWorkMin: null,
            TargetRestMin: null,
            DoneRule: null,
            ResumeNote: null,
            ProjectedNextStartAt: projected,
            Temporal: null,
            Recurrence: null,
            Source: null);
    }

    [Fact]
    public void Build_ChangesWhenProjectedNextStartChanges()
    {
        var a = new V1TileListResponse(
            Items: [NewTile("t1", "2026-04-02T05:00:00Z")],
            Count: 1,
            NextCursor: null);
        var b = new V1TileListResponse(
            Items: [NewTile("t1", "2026-04-02T05:05:00Z")],
            Count: 1,
            NextCursor: null);

        var hashA = TileHashResolver.Build(a);
        var hashB = TileHashResolver.Build(b);

        Assert.NotEqual(hashA, hashB);
    }
}
