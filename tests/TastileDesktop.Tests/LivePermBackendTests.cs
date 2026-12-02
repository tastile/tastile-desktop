using System;
using System.Linq;
using System.Threading.Tasks;
using TastileDesktop.Services;
using Xunit;

namespace TastileDesktop.Tests;

/// <summary>
/// Live contract test against a running Tastile backend (root#155 B3: the
/// permanent backend on the always-on Windows host).
///
/// The test is opt-in: without the environment variables below it is skipped,
/// so local runs and CI stay hermetic. It exercises the real client code
/// paths — Better Auth sign-in, the API-token mint, and the Core API
/// client — against a real Web + Core pair, which the mock-based unit tests
/// cannot prove.
///
/// Required environment:
///   TASTILE_LIVE_WEB_BASE   web origin, e.g. https://app.localhost
///   TASTILE_LIVE_API_BASE   core origin, e.g. https://api.localhost
///   TASTILE_LIVE_EMAIL      dedicated owner email
///   TASTILE_LIVE_PASSWORD   dedicated owner password
/// </summary>
public sealed class LivePermBackendTests
{
    private static string Env(string name) =>
        Environment.GetEnvironmentVariable(name) ?? string.Empty;

    private static bool Configured =>
        !string.IsNullOrWhiteSpace(Env("TASTILE_LIVE_WEB_BASE"))
        && !string.IsNullOrWhiteSpace(Env("TASTILE_LIVE_API_BASE"))
        && !string.IsNullOrWhiteSpace(Env("TASTILE_LIVE_EMAIL"))
        && !string.IsNullOrWhiteSpace(Env("TASTILE_LIVE_PASSWORD"));

    [LiveFact]
    public async Task LiveBackend_SignIn_MintToken_And_ReadTiles()
    {
        var webBase = Env("TASTILE_LIVE_WEB_BASE").TrimEnd('/');
        var apiBase = Env("TASTILE_LIVE_API_BASE").TrimEnd('/');

        var auth = new BetterAuthHttpClient(webBase);
        var signIn = await auth.SignInAsync(Env("TASTILE_LIVE_EMAIL"), Env("TASTILE_LIVE_PASSWORD"));
        // SetCookie carries the Better Auth session token value itself (the
        // production client treats it as the bearer credential, not a header).
        Assert.False(string.IsNullOrWhiteSpace(signIn.SetCookie), "sign-in must return a session token");

        // Mirror the real client path: the session token mints a long-lived
        // Core API token via /api/mobile/api-token (Bearer auth, no cookie).
        var minted = await auth.MintApiTokenAsync(signIn.SetCookie);
        Assert.False(string.IsNullOrWhiteSpace(minted.Token), "api-token mint must return a token");

        var api = new CoreApiClient(apiBase, () => Task.FromResult<string?>(minted.Token));
        Assert.True(await api.CheckHealthAsync(), "core health check must succeed with the minted token");

        var tiles = await api.GetTilesAsync();
        Assert.NotNull(tiles);
    }
}

/// <summary>
/// A <see cref="FactAttribute"/> that skips itself unless the live-backend
/// environment variables are present. Keeps the live test opt-in without
/// removing it from the suite.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        var required = new[]
        {
            "TASTILE_LIVE_WEB_BASE",
            "TASTILE_LIVE_API_BASE",
            "TASTILE_LIVE_EMAIL",
            "TASTILE_LIVE_PASSWORD",
        };

        var missing = required
            .Where(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            .ToList();

        if (missing.Count > 0)
        {
            Skip = "live backend test requires " + string.Join(", ", missing);
        }
    }
}
