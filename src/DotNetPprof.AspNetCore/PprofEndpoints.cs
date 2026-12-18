using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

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

        return group;
    }

    private static async Task<IResult> Collect(HttpContext ctx, ProfileKind kind, int seconds)
    {
        if (seconds is < 1 or > 600)
            return Results.BadRequest("seconds must be between 1 and 600");

        try
        {
            var profile = await PprofCollector.CollectAsync(kind, TimeSpan.FromSeconds(seconds), ctx.RequestAborted);
            return Results.File(profile.ToGzipBytes(), "application/octet-stream", "profile");
        }
        catch (ProfilerBusyException e)
        {
            return Results.Problem(e.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ProfilerUnavailableException e)
        {
            return Results.Problem(e.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private const string IndexHtml = """
        <!DOCTYPE html>
        <html><head><title>/debug/pprof</title></head><body>
        <h1>/debug/pprof (.NET)</h1>
        <table>
        <tr><td><a href="profile?seconds=30">profile</a></td><td>CPU (threads running managed code), seconds=30</td></tr>
        <tr><td><a href="wall?seconds=30">wall</a></td><td>Wall clock (all managed threads, also waiting), seconds=30</td></tr>
        <tr><td><a href="allocs?seconds=10">allocs</a></td><td>Allocation sampling (AllocationTick), seconds=10</td></tr>
        <tr><td><a href="mutex?seconds=10">mutex</a></td><td>Lock contention, seconds=10</td></tr>
        </table>
        <p>Use: <code>go tool pprof -http=: http://HOST/debug/pprof/profile?seconds=30</code></p>
        </body></html>
        """;
}
