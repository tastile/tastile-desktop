using TastileDesktop.Models;

namespace TastileDesktop.Services;

public static class TileHashResolver
{
    public static string Build(V1TileListResponse current)
    {
        if (current?.Items == null)
        {
            return string.Empty;
        }

        return string.Join(",", current.Items.Select(t =>
            $"{t.Id}:{t.Lifecycle}:{t.ResumeNote}:{t.WorkedMinutes}:{t.BreakMinutes}:{t.ProjectedNextStartAt}:{t.Temporal?.FixedStart}:{t.Temporal?.FixedEnd}:{t.Temporal?.ActiveStart}:{t.Temporal?.ActiveEnd}"));
    }
}
