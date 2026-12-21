using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using DotNetPprof.Proto;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetPprof;

public static class PprofEndpoints
{
    /// <summary>
    /// Maps Go-style pprof endpoints, so <c>go tool pprof http://host/debug/pprof/profile</c> works.
    /// These endpoints expose internals of the process: protect them (RequireAuthorization, a separate port, ...).
    /// </summary>
    public static RouteGroupBuilder MapPprof(this IEndpointRouteBuilder endpoints, string prefix = "/debug/pprof")
    {
        var group = endpoints.MapGroup(prefix);

        group.MapGet("/", () => Results.Content(IndexHtml, "text/html; charset=utf-8"));
        group.MapGet("/profile", (HttpContext ctx, int? seconds, string? mode) =>
            Collect(ctx, string.Equals(mode, "wall", StringComparison.OrdinalIgnoreCase) ? ProfileKind.Wall : ProfileKind.Cpu, seconds ?? 30));
        group.MapGet("/wall", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Wall, seconds ?? 30));
        group.MapGet("/allocs", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Allocs, seconds ?? 10));
        group.MapGet("/mutex", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Mutex, seconds ?? 10));
        group.MapGet("/heap", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Heap, seconds ?? 30));
        group.MapGet("/block", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Block, seconds ?? 10));

        return group;
    }

    private static async Task Collect(HttpContext ctx, ProfileKind kind, int seconds)
    {
        if (seconds is < 1 or > 600)
        {
            await Error(ctx, StatusCodes.Status400BadRequest, "seconds must be between 1 and 600");
            return;
        }

        var response = ctx.Response;
        var log = ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("DotNetPprof");
        // go tool pprof waits 1.5 x seconds + 5 s for the response headers, and then as long as the body takes. The
        // headers wait for the profile, so a profile that cannot be made (refused at the start, or at the stop because
        // records were lost) gets an error status with its reason, which go tool pprof prints. Only a stop that would
        // run past that wait gets the headers first, as 200: a failure after that can only cut the connection.
        var headersBy = Stopwatch.GetTimestamp() + (long)((seconds * 1.5 + 5 - HeaderMarginSeconds) * Stopwatch.Frequency);
        var gate = new SemaphoreSlim(1, 1);
        var answered = false;
        using var early = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var earlyHeaders = SendHeadersAt(headersBy);

        ProfileBuilder? profile = null;
        Exception? error = null;
        try { profile = await PprofCollector.CollectAsync(kind, TimeSpan.FromSeconds(seconds), ctx.RequestAborted); }
        catch (Exception e) { error = e; }

        await gate.WaitAsync(CancellationToken.None);
        try
        {
            answered = true;
            early.Cancel();
            if (profile is not null)
            {
                if (profile.Quality is { Level: QualityLevel.Degraded } quality)
                    log?.LogWarning("dotnet-pprof: the {Kind} profile is degraded: {Issues}", kind,
                        string.Join("; ", quality.Issues.Where(i => i.Degrades).Select(i => i.Message)));
                if (!response.HasStarted)
                {
                    SetProfileHeaders();
                    if (profile.Quality is { } q) response.Headers[QualityHeader] = QualityHeaderValue(q);
                }
                await response.Body.WriteAsync(profile.ToGzipBytes(), ctx.RequestAborted);
                return;
            }
            if (error is OperationCanceledException && ctx.RequestAborted.IsCancellationRequested) return; // the client went away
            var status = error switch
            {
                ProfilerBusyException => StatusCodes.Status409Conflict,
                ProfilerUnavailableException => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError,
            };
            if (!response.HasStarted)
            {
                if (status == StatusCodes.Status500InternalServerError)
                    log?.LogWarning("dotnet-pprof: the {Kind} profile failed: {Message}", kind, error!.Message);
                await Error(ctx, status, error!.Message);
                return;
            }
            // The status is already 200: cut the connection so the client reports an error instead of reading a bad profile.
            // The client cannot be told why any more: the app's log says it.
            log?.LogError(error, "dotnet-pprof: the {Kind} profile failed: {Message}", kind, error!.Message);
            ctx.Abort();
        }
        finally
        {
            gate.Release();
            try { await earlyHeaders; }
            catch (Exception) { /* not needed any more, or the client went away */ }
        }

        void SetProfileHeaders()
        {
            response.ContentType = "application/octet-stream";
            response.Headers.ContentDisposition = "attachment; filename=\"profile\"";
        }

        async Task SendHeadersAt(long timestamp)
        {
            var wait = TimeSpan.FromSeconds((timestamp - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, early.Token);
            await gate.WaitAsync(early.Token);
            try
            {
                if (answered) return;
                SetProfileHeaders();
                await response.StartAsync(ctx.RequestAborted);
                await response.Body.FlushAsync(ctx.RequestAborted); // Kestrel holds the headers until a flush.
            }
            finally { gate.Release(); }
        }
    }

    /// <summary>The headers go out this long before go tool pprof would stop waiting for them.</summary>
    private const double HeaderMarginSeconds = 1;

    /// <summary>
    /// The profile's quality, for a client that checks it (curl -D -): <c>ok</c> or <c>degraded</c>, the kinds of the
    /// issues that degrade it, and the share of records lost where it is measured. go tool pprof ignores it; the app's
    /// log has the messages.
    /// </summary>
    internal const string QualityHeader = "X-Dotnet-Pprof-Quality";

    internal static string QualityHeaderValue(RecordingQuality quality)
    {
        var parts = new List<string> { quality.Level == QualityLevel.Degraded ? "degraded" : "ok" };
        var degrading = quality.Issues.Where(i => i.Degrades).Select(i => i.Kind.ToString()).Distinct().ToArray();
        if (degrading.Length > 0) parts.Add("issues=" + string.Join(",", degrading));
        parts.Add("source=" + quality.Source.ToString().ToLowerInvariant());
        if (quality.LossRatio is { } loss) parts.Add(FormattableString.Invariant($"lost={loss * 100:0.##}%"));
        return string.Join("; ", parts);
    }

    /// <summary>
    /// An error the way Go's net/http/pprof writes it: plain text with the X-Go-Pprof header,
    /// so go tool pprof prints the reason ("server response: 409 Conflict - profiling is already in use").
    /// </summary>
    private static Task Error(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.Headers["X-Go-Pprof"] = "1";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return ctx.Response.WriteAsync(message + "\n", ctx.RequestAborted);
    }

    private const string IndexHtml = """
        <!DOCTYPE html>
        <html><head><title>/debug/pprof</title></head><body>
        <h1>/debug/pprof (.NET)</h1>
        <table>
        <tr><td><a href="profile?seconds=30">profile</a></td><td>CPU (Linux: every thread, all code; elsewhere threads running managed code), seconds=30</td></tr>
        <tr><td><a href="wall?seconds=30">wall</a></td><td>Wall clock (all managed threads, also waiting), seconds=30</td></tr>
        <tr><td><a href="allocs?seconds=10">allocs</a></td><td>Allocations (randomized sampling, estimated objects and bytes), seconds=10</td></tr>
        <tr><td><a href="mutex?seconds=10">mutex</a></td><td>Lock contention, seconds=10</td></tr>
        <tr><td><a href="heap?seconds=30">heap</a></td><td>Live heap: sampled allocations of the last seconds still alive after a full GC, seconds=30</td></tr>
        <tr><td><a href="block?seconds=10">block</a></td><td>Off-CPU: where threads block and for how long (Linux perf_event), seconds=10</td></tr>
        </table>
        <p>Use: <code>go tool pprof -http=: http://HOST/debug/pprof/profile?seconds=30</code></p>
        </body></html>
        """;
}
