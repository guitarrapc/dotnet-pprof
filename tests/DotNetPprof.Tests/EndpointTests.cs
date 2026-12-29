using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace DotNetPprof.Tests;

/// <summary>MapPprof's limits (PprofEndpointOptions), and a client that goes away while it records.</summary>
[Collection(nameof(LifecycleState))]
public sealed class EndpointTests
{
    private static async Task<WebApplication> App(Action<PprofEndpointOptions>? configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        if (configure is null) app.MapPprof();
        else app.MapPprof(configure);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultsAreUnchanged()
    {
        await using var app = await App(null);
        using var client = app.GetTestClient();
        var tooLong = await client.GetAsync("/debug/pprof/allocs?seconds=601", Token);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("seconds must be between 1 and 600\n", await tooLong.Content.ReadAsStringAsync(Token));
        var index = await client.GetStringAsync("/debug/pprof/", Token);
        Assert.Contains("heap?seconds=30", index);
    }

    [Theory]
    [InlineData("/debug/pprof", "", "/debug/pprof", "./pprof/")]
    [InlineData("/debug/pprof", "", "/debug/pprof/", "")]
    [InlineData("/diag", "", "/diag", "./diag/")]
    [InlineData("/diag", "", "/diag/", "")]
    [InlineData("/diag", "/app", "/app/diag", "./diag/")]
    [InlineData("/diag", "/app", "/app/diag/", "")]
    [InlineData("/{tenant}/p", "", "/a%22b/p", "./p/")]
    [InlineData("", "", "/", "")]
    [InlineData("", "/app", "/app", "./app/")]
    public async Task IndexPageLinksToWhereItIs(string prefix, string pathBase, string address, string links)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UsePathBase(pathBase);
        app.UseRouting();
        app.MapPprof(prefix);
        await app.StartAsync(Token);
        using var client = app.GetTestClient();
        var page = await client.GetStringAsync(address, Token);

        var href = System.Text.RegularExpressions.Regex.Match(page, "href=\"([^\"]*allocs[^\"]*)\"").Groups[1].Value;
        Assert.Equal(links + "allocs?seconds=10", href);
        // As a browser follows it: 400 is the endpoint's own answer (an unknown path is 404).
        var target = new Uri(new Uri(client.BaseAddress!, address), href.Replace("seconds=10", "seconds=0"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(target, Token)).StatusCode);
        var shown = address.TrimEnd('/');
        Assert.Contains($"<title>{shown}</title>", page);
        Assert.Contains($"&quot;http://localhost{shown}/profile?seconds=30&quot;", page);
    }

    [Fact]
    public async Task ShutdownDoesNotWaitForTheRecording()
    {
        await using var app = await App(null);
        using var client = app.GetTestClient();
        var request = client.GetAsync("/debug/pprof/allocs?seconds=60", Token);
        await Task.Delay(1000, Token);
        app.Lifetime.StopApplication();
        var response = await request.WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("the app is shutting down\n", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task LongerThanMaxDurationIsRefused()
    {
        await using var app = await App(o => o.MaxDuration = TimeSpan.FromSeconds(5));
        using var client = app.GetTestClient();
        var response = await client.GetAsync("/debug/pprof/allocs?seconds=6", Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("X-Go-Pprof").Single());
        Assert.Equal("seconds must be between 1 and 5\n", await response.Content.ReadAsStringAsync(Token));
        // The defaults (30 s, 10 s) are cut to the limit, on the index page too.
        Assert.Contains("profile?seconds=5", await client.GetStringAsync("/debug/pprof/", Token));
    }

    [Fact]
    public async Task DefaultLengthIsCutToMaxDuration()
    {
        await using var app = await App(o => o.MaxDuration = TimeSpan.FromSeconds(1));
        using var client = app.GetTestClient();
        var started = DateTime.UtcNow;
        var response = await client.GetAsync("/debug/pprof/allocs", Token); // 10 s by default
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task ProfilesLeftOutAreNotServed()
    {
        await using var app = await App(o => o.Profiles = PprofEndpointProfiles.All & ~(PprofEndpointProfiles.Heap | PprofEndpointProfiles.Wall));
        using var client = app.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/debug/pprof/heap?seconds=1", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/debug/pprof/wall?seconds=1", Token)).StatusCode);
        var wallMode = await client.GetAsync("/debug/pprof/profile?seconds=1&mode=wall", Token);
        Assert.Equal(HttpStatusCode.NotFound, wallMode.StatusCode);
        Assert.Contains("PprofEndpointOptions.Profiles", await wallMode.Content.ReadAsStringAsync(Token));
        var index = await client.GetStringAsync("/debug/pprof/", Token);
        Assert.DoesNotContain("heap?", index);
        Assert.DoesNotContain("wall?", index);
        Assert.Contains("allocs?", index);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(601)]
    public async Task MaxDurationOutOfRangeIsRefusedAtTheMap(int seconds)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        Assert.Throws<ArgumentOutOfRangeException>(() => app.MapPprof(o => o.MaxDuration = TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task ClientGoneWhileRecordingFreesTheProfiler()
    {
        await using var app = await App(null);
        using var client = app.GetTestClient();
        using var gcs = new InducedGcCounter();
        var forced = await gcs.InducedSoFarAsync();
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            cts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/debug/pprof/heap?seconds=30", cts.Token));
        }
        // The recording is discarded, without the heap profile's full GC: wait until the profiler is free (a start that
        // is aborted again makes no GC either), then count the forced GCs.
        var free = false;
        for (var i = 0; i < 100 && !free; i++)
        {
            try { await ProfileRecording.Start([ProfileKind.Mutex]).AbortAsync(); free = true; }
            catch (ProfilerBusyException) { await Task.Delay(50, Token); }
        }
        Assert.True(free, "the profiler is still busy 5 s after the client went away");
        Assert.Equal(forced, await gcs.InducedSoFarAsync());
        // And the next request can start.
        var next = await client.GetAsync("/debug/pprof/allocs?seconds=1", Token);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryProfileHasTheQualityHeader(bool headersFirst)
    {
        var margin = PprofEndpoints.HeaderMarginSeconds;
        // seconds=1: the headers would go out after 6.5 s, now after 0.5 s, before the profile is made.
        if (headersFirst) PprofEndpoints.HeaderMarginSeconds = 6;
        try
        {
            await using var app = await App(null);
            using var client = app.GetTestClient();
            var response = await client.GetAsync("/debug/pprof/allocs?seconds=1", Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var quality = Assert.Single(response.Headers.GetValues("X-Dotnet-Pprof-Quality"));
            // The little that an idle host allocates in a second can come from frames without a name: a note, and still ok.
            Assert.Matches(headersFirst ? "^unknown; reason=headers-sent-first$" : "^ok(; notes=NamesMissing)?; source=runtime; lost=0%$", quality);
            var body = await response.Content.ReadAsByteArrayAsync(Token);
            Assert.True(body.Length > 2 && body[0] == 0x1f && body[1] == 0x8b);
        }
        finally { PprofEndpoints.HeaderMarginSeconds = margin; }
    }
}
