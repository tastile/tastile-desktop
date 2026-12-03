using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TastileDesktop.Models;
using TastileDesktop.Services;

namespace TastileDesktop.Tests;

public sealed class CoreApiClientTests
{
    [Fact]
    public async Task GetTilesAsync_AttachesBearerToken()
    {
        string? capturedAuthorization = null;
        var client = new CoreApiClient(
            new HttpClient(new StubHandler(request =>
            {
                capturedAuthorization = request.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "items": [], "count": 0, "next_cursor": null }"""),
                };
            }))
            {
                BaseAddress = new Uri("http://localhost:3140"),
            },
            getAccessToken: () => Task.FromResult<string?>("access-token-1"));

        _ = await client.GetTilesAsync();

        Assert.Equal("Bearer access-token-1", capturedAuthorization);
    }

    [Fact]
    public async Task GetTilesAsync_RefreshesOnceAfterUnauthorized()
    {
        var seenAuthorization = new List<string?>();
        var attempts = 0;
        string currentToken = "expired-session-token";
        var client = new CoreApiClient(
            new HttpClient(new StubHandler(request =>
            {
                attempts++;
                seenAuthorization.Add(request.Headers.Authorization?.ToString());
                return attempts == 1
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{ "items": [], "count": 0, "next_cursor": null }"""),
                    };
            }))
            {
                BaseAddress = new Uri("http://localhost:3140"),
            },
            getAccessToken: () => Task.FromResult<string?>(currentToken),
            refreshTokens: () =>
            {
                currentToken = "fresh-session-token";
                return Task.FromResult<AuthSession?>(new AuthSession(
                    SessionToken: "fresh-session-token",
                    ApiToken: "fresh-api-token",
                    UserId: "user-1",
                    Email: "user@example.com",
                    ExpiresAt: DateTimeOffset.UtcNow.AddHours(1)));
            });

        var response = await client.GetTilesAsync();

        Assert.NotNull(response);
        Assert.Equal(2, attempts);
        // The 401 retry path must use the BetterAuth session token as Bearer
        // (PROJECT-TRUTH §Authentication). The legacy id_token / refresh
        // token fields are no longer part of AuthSession.
        Assert.Equal(["Bearer expired-session-token", "Bearer fresh-session-token"], seenAuthorization);
        Assert.DoesNotContain(seenAuthorization, header => header?.Contains("fresh-api-token", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task UpdateTileAsync_ThrowsNotSupportedOnV1()
    {
        // v1 UpdateTilePayload uses (tile_id, title, description, color, icon,
        // external_id); the existing CreateTileRequest carries v0-shaped
        // fields that don't map. Surface the gap explicitly instead of
        // posting a body the server will reject with a confusing 400.
        var client = new CoreApiClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)))
        {
            BaseAddress = new Uri("http://localhost:3140"),
        });

        var request = new CreateTileRequest(
            Title: "Updated title",
            NextAction: "Updated action",
            DoneDefinition: "Updated done",
            Temporal: null,
            Objective: null,
            Interruption: null,
            Automation: null,
            Annotation: null,
            ConflictResolution: null);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(
            () => client.UpdateTileAsync("tile-1", request));
        Assert.Contains("UpdateTileAsync", ex.Message);
    }

    [Fact]
    public async Task StreamStateEventsAsync_NotSupportedOnV1()
    {
        var client = new CoreApiClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)))
        {
            BaseAddress = new Uri("http://localhost:3140"),
        });

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in client.StreamStateEventsAsync())
            {
                // should never produce values
            }
        });
    }

    [Fact]
    public async Task GetTimelineForViewportAsync_UsesYearEndpoint_ForYearRange()
    {
        string? capturedPathAndQuery = null;
        var client = new CoreApiClient(new HttpClient(new StubHandler(request =>
        {
            capturedPathAndQuery = request.RequestUri?.PathAndQuery;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                [
                  {
                    "placement_id": "p-1",
                    "tile_id": "tile-1",
                    "content": { "title": "Planning", "description": null },
                    "role": 0,
                    "span": { "start": "2026-04-08T01:00:00Z", "end": "2026-04-08T02:00:00Z" },
                    "resolution": { "state": 0 }
                  }
                ]
                """),
            };
        }))
        {
            BaseAddress = new Uri("http://localhost:3140"),
        });

        var viewport = new TimelineViewportSettings(
            ScaleUnit: TimelineScaleUnit.Month,
            RangeMode: TimelineRangeMode.Year1,
            AnchorLocal: new DateTimeOffset(2026, 4, 8, 9, 0, 0, TimeSpan.FromHours(9)));
        var timeline = await client.GetTimelineForViewportAsync(viewport);

        Assert.NotNull(timeline);
        Assert.Equal("/v1/calendar/year?anchor=2026-04-08T00%3A00%3A00.0000000Z&tz_offset=32400", capturedPathAndQuery);
        Assert.Single(timeline!.Items);
        Assert.Equal("tile-1", timeline.Items[0].TileId);
        Assert.Equal("Planning", timeline.Items[0].Title);
        Assert.Equal("scheduled", timeline.Items[0].Kind);
        Assert.Equal(60, timeline.Items[0].DurationMin);
    }

    [Fact]
    public async Task GetTimelineForViewportAsync_MapsResolutionState_ToKind()
    {
        var client = new CoreApiClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                [
                  {
                    "placement_id": "p-open",
                    "tile_id": "tile-open",
                    "content": { "title": "Open item" },
                    "role": 0,
                    "span": { "start": "2026-04-08T01:00:00Z", "end": "2026-04-08T02:00:00Z" },
                    "resolution": { "state": 0 }
                  },
                  {
                    "placement_id": "p-blocked",
                    "tile_id": "tile-blocked",
                    "content": { "title": "Blocked item" },
                    "role": 0,
                    "span": { "start": "2026-04-08T03:00:00Z", "end": "2026-04-08T04:00:00Z" },
                    "resolution": { "state": 2 }
                  },
                  {
                    "placement_id": "p-closed",
                    "tile_id": "tile-closed",
                    "content": { "title": "Closed item" },
                    "role": 0,
                    "span": { "start": "2026-04-08T05:00:00Z", "end": "2026-04-08T06:00:00Z" },
                    "resolution": { "state": 1 }
                  },
                  {
                    "placement_id": "p-label",
                    "tile_id": "tile-label",
                    "content": { "title": "Label item" },
                    "role": 1,
                    "span": { "start": "2026-04-08T07:00:00Z", "end": "2026-04-08T08:00:00Z" },
                    "resolution": { "state": 0 }
                  }
                ]
                """),
            }))
        {
            BaseAddress = new Uri("http://localhost:3140"),
        });

        var viewport = new TimelineViewportSettings(
            ScaleUnit: TimelineScaleUnit.Day,
            RangeMode: TimelineRangeMode.Day24,
            AnchorLocal: new DateTimeOffset(2026, 4, 8, 9, 0, 0, TimeSpan.FromHours(9)));

        var timeline = await client.GetTimelineForViewportAsync(viewport);

        Assert.NotNull(timeline);
        Assert.Equal(4, timeline!.Items.Count);
        Assert.Equal("scheduled", timeline.Items[0].Kind);
        Assert.Equal("blocked", timeline.Items[1].Kind);
        Assert.Equal("closed", timeline.Items[2].Kind);
        Assert.Equal("label", timeline.Items[3].Kind);
        Assert.Equal("label", timeline.Items[3].SemanticRole);
    }

    [Fact]
    public async Task GetTodayTimelineAsync_MapsFlatArrayResponse()
    {
        var client = new CoreApiClient(new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                [
                  {
                    "placement_id": "p-1",
                    "tile_id": "tile-1",
                    "content": { "title": "Today item" },
                    "role": 0,
                    "span": { "start": "2026-04-08T01:00:00Z", "end": "2026-04-08T01:30:00Z" },
                    "resolution": { "state": 0 }
                  }
                ]
                """),
            }))
        {
            BaseAddress = new Uri("http://localhost:3140"),
        });

        var timeline = await client.GetTodayTimelineAsync();

        Assert.NotNull(timeline);
        Assert.Single(timeline!.Items);
        Assert.Equal("Today item", timeline.Items[0].Title);
        Assert.Equal(30, timeline.Items[0].DurationMin);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
