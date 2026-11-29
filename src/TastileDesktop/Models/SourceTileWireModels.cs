using System.Text.Json;
using System.Text.Json.Serialization;

namespace TastileDesktop.Models;

// SourceTile wire models (tastile-core v1/14 §17; desktop NF04-D04).
// `POST /v1/source-tiles` carries the canonical schedule definition that
// recurring create/edit must use — `POST /v1/tiles` rejects recurring
// kinds with 410. Opaque sub-documents (`completion`, `planning`,
// `generation`, `split_policy`, `window`) stay `JsonElement` so the
// mapper owns their shape without duplicating the server schema.

/// <summary>Wire `ScheduleTileDefinition` (`tile` section of the payload).</summary>
public sealed record SourceTileDefinitionWire(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("color")] string? Color,
    [property: JsonPropertyName("icon")] string? Icon,
    [property: JsonPropertyName("external_id")] string? ExternalId);

/// <summary>Wire `SchedulePlanDefinition`. The scalar lists carry opaque JSON entries.</summary>
public sealed record SourceTilePlanWire(
    [property: JsonPropertyName("role")] int Role,
    [property: JsonPropertyName("completion")] JsonElement Completion,
    [property: JsonPropertyName("planning")] JsonElement Planning,
    [property: JsonPropertyName("metrics")] JsonElement Metrics,
    [property: JsonPropertyName("decisions")] JsonElement Decisions,
    [property: JsonPropertyName("references")] JsonElement References);

/// <summary>Wire `SourceScheduleDefinition` (`schedule` section).</summary>
public sealed record SourceScheduleDefinitionWire(
    [property: JsonPropertyName("required_duration_ms")] long RequiredDurationMs,
    [property: JsonPropertyName("generation")] JsonElement Generation,
    [property: JsonPropertyName("window")] JsonElement Window,
    [property: JsonPropertyName("split_policy")] JsonElement SplitPolicy,
    [property: JsonPropertyName("priority")] int Priority);

/// <summary>
/// Wire `CreateSourceTilePayload` — the `payload` member of the command
/// envelope sent to `POST /v1/source-tiles`.
/// </summary>
public sealed record SourceTileCreatePayloadWire(
    [property: JsonPropertyName("tile")] SourceTileDefinitionWire Tile,
    [property: JsonPropertyName("plan")] SourceTilePlanWire Plan,
    [property: JsonPropertyName("flows")] JsonElement Flows,
    // `schedule` stays an opaque JsonElement: the update path merges the
    // persisted schedule verbatim, so members the typed record does not
    // model (`scope_window`, `active_condition`, future fields) must
    // survive serialization instead of being dropped (desktop#80).
    [property: JsonPropertyName("schedule")] JsonElement Schedule,
    [property: JsonPropertyName("horizon")] SpanWire Horizon,
    // core's command payload models `relations` as a sequence
    // (`Vec<SourceRelationDefinitionPayload>` with `#[serde(default)]`).
    // An explicit `null` is rejected with "invalid type: null, expected a
    // sequence", so a missing relation list is omitted instead of nulled.
    [property: JsonPropertyName("relations")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Relations = null,
    [property: JsonPropertyName("source_client_local_id")] string? SourceClientLocalId = null);
