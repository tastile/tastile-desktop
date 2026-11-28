using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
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
/// paths — Better Auth sign-in, the API-token bridge, and the Core API
/// client — against a real Web + Core pair, which the mock-based unit tests
/// cannot prove.
///
/// Required environment:
///   TASTILE_LIVE_WEB_BASE   web origin, e.g. http://127.0.0.1:3120
///   TASTILE_LIVE_API_BASE   core origin, e.g. http://127.0.0.1:31470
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
    public async Task LiveBackend_SignIn_Bridge_And_ReadTiles()
    {
        var webBase = Env("TASTILE_LIVE_WEB_BASE").TrimEnd('/');
        var apiBase = Env("TASTILE_LIVE_API_BASE").TrimEnd('/');

        var auth = new BetterAuthHttpClient(webBase);
        var signIn = await auth.SignInAsync(Env("TASTILE_LIVE_EMAIL"), Env("TASTILE_LIVE_PASSWORD"));
        Assert.False(string.IsNullOrWhiteSpace(signIn.SetCookie), "sign-in must return a session cookie");

        var sessionCookie = ExtractCookiePair(signIn.SetCookie, "better-auth.session_token");
        Assert.False(string.IsNullOrWhiteSpace(sessionCookie), "sign-in cookie must carry the session token");

        // The bridge exchanges the Better Auth session for the Core API token
        // cookie (`tastile_api_token`) that the desktop stores in DPAPI.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var bridgeRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"{webBase}/api/auth/bridge?next=/dashboard");
        bridgeRequest.Headers.Add("Cookie", sessionCookie);
        using var bridgeResponse = await http.SendAsync(bridgeRequest);
        var bridgeCookie = ExtractSetCookieValue(bridgeResponse, "tastile_api_token");
        Assert.False(string.IsNullOrWhiteSpace(bridgeCookie), "bridge must issue tastile_api_token");

        var api = new CoreApiClient(apiBase, () => Task.FromResult<string?>(bridgeCookie));
        Assert.True(await api.CheckHealthAsync(), "core health check must succeed with the bridged token");

        var tiles = await api.GetTilesAsync();
        Assert.NotNull(tiles);
    }

    // TLS deployments pin Better Auth cookies with the RFC 6265 `__Secure-`
    // / `__Host-` name prefixes; match on the unprefixed name but keep the
    // wire name intact for the Cookie header.
    private static readonly string[] CookieNamePrefixes = ["__Secure-", "__Host-"];

    private static string StripCookiePrefix(string name)
    {
        foreach (var prefix in CookieNamePrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return name[prefix.Length..];
            }
        }

        return name;
    }

    private static string ExtractCookiePair(string setCookie, string name)
    {
        foreach (var part in setCookie.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Trim();
            var idx = pair.IndexOf('=');
            if (idx <= 0)
            {
                continue;
            }

            if (string.Equals(StripCookiePrefix(pair[..idx]), name, StringComparison.Ordinal))
            {
                return pair;
            }
        }

        return string.Empty;
    }

    private static string ExtractCookieValue(string setCookie, string name)
    {
        var pair = ExtractCookiePair(setCookie, name);
        if (pair.Length == 0)
        {
            return string.Empty;
        }

        return pair[(pair.IndexOf('=') + 1)..];
    }

    private static string ExtractSetCookieValue(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return string.Empty;
        }

        foreach (var value in values)
        {
            var match = ExtractCookieValue(value, name);
            if (!string.IsNullOrEmpty(match))
            {
                return match;
            }
        }

        return string.Empty;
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
