using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using TastileDesktop.Models;
using TastileDesktop.Services;
using Xunit;

namespace TastileDesktop.Tests;

/// <summary>
/// Cross-client live scenario against a running Tastile backend
/// (root#155 B3): the Desktop client creates a recurring Source through the
/// production path — <see cref="CreateTileSourceMapper"/> builds the wire
/// payload, <see cref="SyncCommandService"/> persists it in the command
/// outbox and flushes it to <c>POST /v1/source-tiles</c> — and then edits
/// it through <c>PUT /v1/source-tiles/{id}</c>.
///
/// The other clients (CLI, Web) read the same Source afterwards, so the
/// evidence covers create → readback → edit across clients, not a
/// single-client round trip.
///
/// Opt-in: skipped unless the live-backend environment variables are set.
/// </summary>
public sealed class LiveCrossClientTests
{
    private static string Env(string name) =>
        Environment.GetEnvironmentVariable(name) ?? string.Empty;

    [LiveFact]
    public async Task Desktop_Creates_Then_Edits_SourceTile_Through_Mapper_And_Outbox()
    {
        var webBase = Env("TASTILE_LIVE_WEB_BASE").TrimEnd('/');
        var apiBase = Env("TASTILE_LIVE_API_BASE").TrimEnd('/');

        var auth = new BetterAuthHttpClient(webBase);
        var signIn = await auth.SignInAsync(Env("TASTILE_LIVE_EMAIL"), Env("TASTILE_LIVE_PASSWORD"));
        var minted = await auth.MintApiTokenAsync(signIn.SetCookie);
        var bearer = minted.Token;

        var api = new CoreApiClient(apiBase, () => Task.FromResult<string?>(bearer));

        var dir = Path.Combine(Path.GetTempPath(), "tastile-xclient-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new LocalReadModelStore(Path.Combine(dir, "readmodel.db"));
        var outbox = new CommandOutbox(new CommandOutboxStore(Path.Combine(dir, "outbox.db")));
        var sync = new SyncCommandService(api, outbox, store);

        using var http = new HttpClient
        {
            BaseAddress = new Uri(apiBase + "/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        var title = "xclient-source-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var state = new CreateTileFormState
        {
            Title = title,
            Description = "cross-client live scenario",
            ObjectiveMode = "recurring",
            RepeatMode = CreateTileRepeatMode.Weekly,
            // Desktop weekday chips are Sunday-first (0=Sun..6=Sat).
            RecurrenceWeekdays = new List<int> { 1, 3, 5 },
            TimeOfDayStart = new TimeSpan(10, 0, 0),
            TimeOfDayEnd = new TimeSpan(10, 30, 0),
            ColorHex = "#3b82f6",
        };

        // --- create through the production mapper + outbox ---------------
        Assert.True(
            CreateTileSourceMapper.TryBuildPayload(state, DateTimeOffset.UtcNow, out var payload, out var errorKey),
            "mapper must build the create payload: " + errorKey);
        Assert.NotNull(payload);

        var created = await sync.CreateSourceTileAsync(payload!);
        Assert.True(created.Accepted, "create must be accepted: " + created.Message);
        Assert.NotNull(created.Flush);
        var diag = new System.Text.StringBuilder();
        diag.AppendLine($"XCLIENT_FLUSH confirmed={created.Flush!.Confirmed} conflicts={created.Flush.Conflicts} failed={created.Flush.Failed} remaining={created.Flush.Remaining} stop={created.Flush.StopReason}");
        foreach (var pending in sync.PendingCommands)
        {
            diag.AppendLine($"XCLIENT_PENDING seq={pending.Seq} kind={pending.Kind} method={pending.HttpMethod} path={pending.Path} state={pending.State} attempts={pending.AttemptCount} lastError={pending.LastError}");
            diag.AppendLine($"XCLIENT_ENVELOPE {pending.EnvelopeJson}");
        }
        // Diagnostics stay inside the per-run temp directory — never a
        // fixed host path (desktop#80).
        File.WriteAllText(Path.Combine(dir, "flush-diag.txt"), diag.ToString());
        Assert.Equal(0, created.Flush!.Conflicts);
        Assert.Equal(0, created.Flush.Failed);
        Assert.Equal(0, created.Flush.Remaining);
        Assert.Empty(sync.UnresolvedCommands);

        // --- readback: the created Source exists with the authored title --
        var sourceId = await FindSourceIdAsync(http, title);
        Assert.NotNull(sourceId);

        var detail = await http.GetStringAsync($"/v1/source-tiles/{sourceId}");
        using (var parsed = JsonDocument.Parse(detail))
        {
            Assert.Equal(expected: title, actual: parsed.RootElement.GetProperty("definition").GetProperty("tile").GetProperty("title").GetString());
            Assert.Equal(expected: 1, actual: parsed.RootElement.GetProperty("source").GetProperty("revision").GetInt64());
        }

        // --- edit through the full-replacement PUT path -------------------
        var editedTitle = title + "-edited";
        var editedState = new CreateTileFormState
        {
            Title = editedTitle,
            Description = "cross-client live scenario (edited)",
            ObjectiveMode = "recurring",
            RepeatMode = CreateTileRepeatMode.Weekly,
            RecurrenceWeekdays = new List<int> { 1, 3, 5 },
            TimeOfDayStart = new TimeSpan(11, 0, 0),
            TimeOfDayEnd = new TimeSpan(11, 45, 0),
            ColorHex = "#3b82f6",
        };

        using (var detailDoc = JsonDocument.Parse(detail))
        {
            Assert.True(
                CreateTileSourceMapper.TryBuildUpdatePayload(
                    editedState, DateTimeOffset.UtcNow, detailDoc.RootElement, baseline: null,
                    out var updatePayload, out var expectedRevision, out var mappedId, out var updateError),
                "mapper must build the update payload: " + updateError);
            Assert.NotNull(updatePayload);
            Assert.Equal(expected: 1, actual: expectedRevision);
            Assert.Equal(expected: sourceId, actual: mappedId);

            var updated = await sync.UpdateSourceTileAsync(mappedId!, expectedRevision, updatePayload!);
            Assert.True(updated.Accepted, "update must be accepted: " + updated.Message);
            Assert.NotNull(updated.Flush);
            Assert.Equal(0, updated.Flush!.Conflicts);
            Assert.Equal(0, updated.Flush.Failed);
            Assert.Equal(0, updated.Flush.Remaining);
        }

        var editedDetail = await http.GetStringAsync($"/v1/source-tiles/{sourceId}");
        long editedRevision;
        using (var parsed = JsonDocument.Parse(editedDetail))
        {
            var tile = parsed.RootElement.GetProperty("definition").GetProperty("tile");
            Assert.Equal(expected: editedTitle, actual: tile.GetProperty("title").GetString());
            editedRevision = parsed.RootElement.GetProperty("source").GetProperty("revision").GetInt64();
            Assert.Equal(expected: 2, actual: editedRevision);
        }

        // The worker materializes occurrences/placements asynchronously; a
        // weekly Source that never materializes would silently leave the
        // client with an empty calendar.
        var placements = await WaitForPlacementsAsync(http, sourceId!, TimeSpan.FromSeconds(90));
        Assert.NotNull(placements);
        Assert.NotEmpty(placements!);

        // Semantic assertions, not just non-empty: the edited form authors
        // a weekly Mon/Wed/Fri repeat (desktop chips are Sunday-first:
        // 1=Mon, 3=Wed, 5=Fri) inside a 11:00–11:45 window with the default
        // 30-minute duration. offset_min is null, which core treats as
        // UTC, so placement starts must land at 11:00 UTC on those
        // weekdays and span exactly 30 minutes (desktop#80).
        var expectedWeekdays = new[]
        {
            DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday,
        };
        // WaitForPlacementsAsync already returns only live placements:
        // the endpoint lists placement history and placements closed by
        // the edit above stay returned with `closed: true`.
        var livePlacements = placements!;
        Assert.NotEmpty(livePlacements);
        foreach (var placement in livePlacements)
        {
            var start = DateTimeOffset.Parse(
                placement.GetProperty("start").GetString()!).UtcDateTime;
            var end = DateTimeOffset.Parse(
                placement.GetProperty("end").GetString()!).UtcDateTime;
            Assert.Contains(start.DayOfWeek, expectedWeekdays);
            Assert.Equal(new TimeSpan(11, 0, 0), start.TimeOfDay);
            Assert.Equal(TimeSpan.FromMinutes(30), end - start);
        }
        // A 30-day horizon holds 12–13 Mon/Wed/Fri slots; require a
        // meaningful recurrence count rather than a single materialized
        // placement, while leaving headroom for async worker progress.
        Assert.True(
            livePlacements.Count >= 4,
            $"expected recurring placements across the horizon, got {livePlacements.Count}");
        Console.WriteLine($"XCLIENT_PLACEMENTS={livePlacements.Count}");

        // Evidence for the other clients: the id and title of the Source
        // this Desktop session created and edited.
        Console.WriteLine($"XCLIENT_SOURCE_ID={sourceId}");
        Console.WriteLine($"XCLIENT_SOURCE_TITLE={editedTitle}");

        // Best-effort cleanup: cancel the scenario Source so repeated
        // runs do not accumulate recurring placements on the shared
        // backend. Failure here must not fail the scenario itself.
        try
        {
            // CommandRequest<T> is a flat envelope (expected_revision /
            // idempotency_key / observed_at / payload) — nesting it under
            // an "envelope" key fails deserialization server-side and the
            // cancel silently never applies (desktop#88).
            var cancelBody = JsonSerializer.Serialize(new
            {
                expected_revision = editedRevision,
                idempotency_key = Guid.NewGuid().ToString(),
                observed_at = DateTimeOffset.UtcNow.ToString("O"),
                payload = new { reason = 1 }, // cancel_reason::CLEANUP
            });
            using var cancelRequest = new HttpRequestMessage(
                HttpMethod.Post, $"/v1/source-tiles/{sourceId}/cancel")
            {
                Content = new StringContent(cancelBody, System.Text.Encoding.UTF8, "application/json"),
            };
            var cancelResponse = await http.SendAsync(cancelRequest);
            Console.WriteLine($"XCLIENT_CLEANUP cancel={(int)cancelResponse.StatusCode}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"XCLIENT_CLEANUP failed: {ex.Message}");
        }
    }

    private static async Task<List<JsonElement>?> WaitForPlacementsAsync(
        HttpClient http,
        string sourceTileId,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var body = await http.GetStringAsync($"/v1/source-tiles/{sourceTileId}/placements");
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.GetProperty("items");
            // The endpoint returns placement history: placements closed by
            // a schedule edit stay listed with `closed: true`. Wait for a
            // live placement so the semantic assertions below observe the
            // current schedule, not superseded rows.
            var list = items.EnumerateArray()
                .Where(e => !e.TryGetProperty("closed", out var closed) || closed.ValueKind != JsonValueKind.True)
                .Select(e => e.Clone())
                .ToList();
            if (list.Count > 0)
            {
                return list;
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        return null;
    }

    private static async Task<string?> FindSourceIdAsync(HttpClient http, string title)
    {
        var body = await http.GetStringAsync("/v1/source-tiles?limit=200");
        using var doc = JsonDocument.Parse(body);
        var items = doc.RootElement.GetProperty("items");
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("title", out var t)
                && string.Equals(t.GetString(), title, StringComparison.Ordinal))
            {
                return item.GetProperty("source_tile_id").GetString();
            }
        }

        return null;
    }
}
