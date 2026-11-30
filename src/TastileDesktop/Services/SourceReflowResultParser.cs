using System.Text.Json;
using TastileDesktop.Models;

namespace TastileDesktop.Services;

/// <summary>
/// Parses the `aggregate_meta` block of a reflow `CommandResponse`
/// (apply or preview — both return the same meta shape, v1/14 §17).
/// Pure and OS-independent so the wire contract is unit-testable
/// (desktop#80).
/// </summary>
public static class SourceReflowResultParser
{
    /// <summary>
    /// Extracts placed occurrence/placement counts and the unplaced
    /// occurrence list from a command response body. Returns false when
    /// the body is not a successful command response or carries no
    /// `aggregate_meta` — callers surface <paramref name="errorKey"/>.
    /// </summary>
    public static bool TryParse(
        string? bodyJson,
        out SourceReflowResult? result,
        out string? errorKey)
    {
        result = null;
        errorKey = null;
        if (string.IsNullOrWhiteSpace(bodyJson))
        {
            errorKey = "ReflowSource_EmptyResponse";
            return false;
        }

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(bodyJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            errorKey = "ReflowSource_EmptyResponse";
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("aggregate_meta", out var meta) ||
            meta.ValueKind != JsonValueKind.Object)
        {
            errorKey = "ReflowSource_EmptyResponse";
            return false;
        }

        var occurrences = ReadIdArray(meta, "occurrence_ids");
        var placements = ReadIdArray(meta, "placement_ids");
        var unplaced = new List<UnplacedOccurrenceInfo>();
        if (meta.TryGetProperty("unplaced_occurrences", out var unplacedElement) &&
            unplacedElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in unplacedElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                unplaced.Add(new UnplacedOccurrenceInfo(
                    OccurrenceId: ReadString(entry, "occurrence_id") ?? string.Empty,
                    Reason: ReadInt(entry, "reason") ?? -1,
                    RequiredDurationMs: ReadLong(entry, "required_duration_ms") ?? 0,
                    AvailableDurationMs: ReadLong(entry, "available_duration_ms") ?? 0,
                    BlockedAt: ReadString(entry, "blocked_at"),
                    ConflictingSourceTileId: ReadString(entry, "conflicting_source_tile_id")));
            }
        }

        result = new SourceReflowResult(occurrences, placements, unplaced);
        return true;
    }

    private static int ReadIdArray(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static long? ReadLong(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var parsed)
            ? parsed
            : null;
}
