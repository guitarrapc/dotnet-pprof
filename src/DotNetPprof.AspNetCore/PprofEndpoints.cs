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
        ProfileBuilder profile;
        try
        {
            // Send the headers as soon as the recording runs, like Go's handler sends them before the body.
            // go tool pprof gives up on the headers after 1.5 x seconds + 5 s; the stop and the conversion
            // (slower on a small or busy machine) must not count against that.
            profile = await PprofCollector.CollectAsync(kind, TimeSpan.FromSeconds(seconds), async () =>
            {
                response.ContentType = "application/octet-stream";
                response.Headers.ContentDisposition = "attachment; filename=\"profile\"";
                await response.StartAsync(ctx.RequestAborted);
                await response.Body.FlushAsync(ctx.RequestAborted); // Kestrel holds the headers until a flush.
            }, ctx.RequestAborted);
        }
        catch (ProfilerBusyException e)
        {
            await Error(ctx, StatusCodes.Status409Conflict, e.Message);
            return;
        }
        catch (ProfilerUnavailableException e)
        {
            await Error(ctx, StatusCodes.Status503ServiceUnavailable, e.Message);
            return;
        }
        catch (Exception e) when (response.HasStarted && !ctx.RequestAborted.IsCancellationRequested)
        {
            // The status is already 200: cut the connection so the client reports an error instead of reading a bad profile.
            // The client cannot be told why any more: the app's log says it.
            ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("DotNetPprof").LogError(e, "dotnet-pprof: the {Kind} profile failed: {Message}", kind, e.Message);
            ctx.Abort();
            throw;
        }

        await response.Body.WriteAsync(profile.ToGzipBytes(), ctx.RequestAborted);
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
