using System.Diagnostics;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using DotNetPprof.Proto;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNetPprof;

/// <summary>The profiles <see cref="PprofEndpoints.MapPprof(IEndpointRouteBuilder, Action{PprofEndpointOptions}, string)"/> serves.</summary>
[Flags]
public enum PprofEndpointProfiles
{
    None = 0,
    /// <summary><c>/profile</c> (also <c>?mode=wall</c> when <see cref="Wall"/> is on).</summary>
    Cpu = 1,
    /// <summary><c>/wall</c>.</summary>
    Wall = 2,
    /// <summary><c>/allocs</c>.</summary>
    Allocs = 4,
    /// <summary><c>/mutex</c>.</summary>
    Mutex = 8,
    /// <summary><c>/heap</c>. It ends with a full, blocking GC of the whole heap.</summary>
    Heap = 16,
    /// <summary><c>/block</c>.</summary>
    Block = 32,
    All = Cpu | Wall | Allocs | Mutex | Heap | Block,
}

/// <summary>What the pprof endpoints may cost the app: how long one recording may run, and which profiles they serve.</summary>
public sealed class PprofEndpointOptions
{
    /// <summary>
    /// The longest recording a request may ask for (<c>?seconds=</c>), from 1 s to 600 s (the default). A longer
    /// request gets 400 with the limit. A profile's default length (30 s, 10 s) is cut to it.
    /// </summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromSeconds(PprofEndpoints.MaxSeconds);

    /// <summary>The profiles served (all by default). The others are not mapped (404) and not on the index page.</summary>
    public PprofEndpointProfiles Profiles { get; set; } = PprofEndpointProfiles.All;
}

public static class PprofEndpoints
{
    internal const int MaxSeconds = 600;

    /// <summary>
    /// Maps Go-style pprof endpoints, so <c>go tool pprof http://host/debug/pprof/profile</c> works.
    /// These endpoints expose internals of the process: protect them (RequireAuthorization, a separate port, ...).
    /// </summary>
    public static RouteGroupBuilder MapPprof(this IEndpointRouteBuilder endpoints, string prefix = "/debug/pprof")
        => endpoints.MapPprof(_ => { }, prefix);

    /// <summary>
    /// <see cref="MapPprof(IEndpointRouteBuilder, string)"/> with limits on what a request may cost the app:
    /// <code>
    /// app.MapPprof(o =>
    /// {
    ///     o.MaxDuration = TimeSpan.FromSeconds(30);
    ///     o.Profiles = PprofEndpointProfiles.All &amp; ~PprofEndpointProfiles.Heap; // no full GC on request
    /// });
    /// </code>
    /// </summary>
    public static RouteGroupBuilder MapPprof(this IEndpointRouteBuilder endpoints, Action<PprofEndpointOptions> configure, string prefix = "/debug/pprof")
    {
        var options = new PprofEndpointOptions();
        configure(options);
        if (options.MaxDuration < TimeSpan.FromSeconds(1) || options.MaxDuration > TimeSpan.FromSeconds(MaxSeconds))
            throw new ArgumentOutOfRangeException(nameof(configure), options.MaxDuration, $"MaxDuration must be between 1 s and {MaxSeconds} s.");
        var max = (int)options.MaxDuration.TotalSeconds;
        var on = options.Profiles;
        int Default(int seconds) => Math.Min(seconds, max);

        var group = endpoints.MapGroup(prefix);
        group.MapGet("/", (HttpContext ctx) => Results.Content(IndexHtml(ctx.Request, on, max), "text/html; charset=utf-8"));
        if (on.HasFlag(PprofEndpointProfiles.Cpu))
            group.MapGet("/profile", (HttpContext ctx, int? seconds, string? mode) =>
                string.Equals(mode, "wall", StringComparison.OrdinalIgnoreCase)
                    ? on.HasFlag(PprofEndpointProfiles.Wall)
                        ? Collect(ctx, ProfileKind.Wall, seconds ?? Default(30), max)
                        : Error(ctx, StatusCodes.Status404NotFound, "the wall profile is not served here (PprofEndpointOptions.Profiles)")
                    : Collect(ctx, ProfileKind.Cpu, seconds ?? Default(30), max));
        if (on.HasFlag(PprofEndpointProfiles.Wall))
            group.MapGet("/wall", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Wall, seconds ?? Default(30), max));
        if (on.HasFlag(PprofEndpointProfiles.Allocs))
            group.MapGet("/allocs", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Allocs, seconds ?? Default(10), max));
        if (on.HasFlag(PprofEndpointProfiles.Mutex))
            group.MapGet("/mutex", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Mutex, seconds ?? Default(10), max));
        if (on.HasFlag(PprofEndpointProfiles.Heap))
            group.MapGet("/heap", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Heap, seconds ?? Default(30), max));
        if (on.HasFlag(PprofEndpointProfiles.Block))
            group.MapGet("/block", (HttpContext ctx, int? seconds) => Collect(ctx, ProfileKind.Block, seconds ?? Default(10), max));

        return group;
    }

    private static async Task Collect(HttpContext ctx, ProfileKind kind, int seconds, int maxSeconds)
    {
        if (seconds < 1 || seconds > maxSeconds)
        {
            // Like Go's net/http/pprof for a duration over the server's WriteTimeout: 400 with the limit.
            await Error(ctx, StatusCodes.Status400BadRequest, $"seconds must be between 1 and {maxSeconds}");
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
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,
            ctx.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None);
        try { profile = await PprofCollector.CollectAsync(kind, TimeSpan.FromSeconds(seconds), ended.Token); }
        catch (Exception e) { error = e; }
        // The app shuts down: the recording ends now, not after its seconds, and the client gets a reason.
        if (error is OperationCanceledException && !ctx.RequestAborted.IsCancellationRequested)
            error = new ProfilerUnavailableException("the app is shutting down");

        await gate.WaitAsync(CancellationToken.None);
        try
        {
            answered = true;
            early.Cancel();
            if (profile is not null)
            {
                if (profile.Quality is { Level: QualityLevel.Degraded } quality)
                    log?.LogWarning("dotnet-pprof: the {Kind} profile has limits: {Issues}", kind,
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
                // Not known yet, and a header cannot follow later. Said, not left out, so a client does not take it for ok.
                response.Headers[QualityHeader] = QualityNotKnown;
                await response.StartAsync(ctx.RequestAborted);
                await response.Body.FlushAsync(ctx.RequestAborted); // Kestrel holds the headers until a flush.
            }
            finally { gate.Release(); }
        }
    }

    /// <summary>The headers go out this long before go tool pprof would stop waiting for them (tests change it).</summary>
    internal static double HeaderMarginSeconds = 1;

    /// <summary>
    /// The profile's quality, for a client that checks it (curl -D -): <c>ok</c> or <c>degraded</c>, the kinds of the
    /// issues that degrade it, and the share of records lost where it is measured. go tool pprof ignores it; the app's
    /// log has the messages. Every 200 has it: <see cref="QualityNotKnown"/> when the headers went out before the
    /// profile was made. The profile's own comments have the issues in every case.
    /// </summary>
    internal const string QualityHeader = "X-Dotnet-Pprof-Quality";

    internal const string QualityNotKnown = "unknown; reason=headers-sent-first";

    internal static string QualityHeaderValue(RecordingQuality quality)
    {
        var parts = new List<string> { quality.Level == QualityLevel.Degraded ? "degraded" : "ok" };
        var degrading = quality.Issues.Where(i => i.Degrades).Select(i => i.Kind.ToString()).Distinct().ToArray();
        if (degrading.Length > 0) parts.Add("issues=" + string.Join(",", degrading));
        // What an "ok" does not cover (the limit of the sampler it came from) is named next to it.
        var notes = quality.Issues.Where(i => !i.Degrades).Select(i => i.Kind.ToString()).Distinct().Except(degrading).ToArray();
        if (notes.Length > 0) parts.Add("notes=" + string.Join(",", notes));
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

    private static readonly (PprofEndpointProfiles Profile, string Path, int Seconds, string Description)[] IndexRows =
    [
        (PprofEndpointProfiles.Cpu, "profile", 30, "CPU: where the app computes. Send it requests while this records"),
        (PprofEndpointProfiles.Wall, "wall", 30, "Wall clock: where threads spend their time, also waiting"),
        (PprofEndpointProfiles.Allocs, "allocs", 10, "Allocations (randomized sampling, estimated objects and bytes)"),
        (PprofEndpointProfiles.Mutex, "mutex", 10, "Lock contention"),
        (PprofEndpointProfiles.Heap, "heap", 30, "Live heap: sampled allocations of the last seconds still alive after a full GC"),
        (PprofEndpointProfiles.Block, "block", 10, "Off-CPU: where threads block and for how long (Linux perf_event)"),
    ];

    private static string IndexHtml(HttpRequest request, PprofEndpointProfiles on, int maxSeconds)
    {
        // Where the browser found the page: the prefix of MapPprof, under the PathBase of the app.
        var url = (request.PathBase + request.Path).ToUriComponent();
        var path = url.TrimEnd('/');
        // The links are relative, so they also work behind a proxy that puts something in front of the path. Without a slash at
        // the end of the address they start at its last part: "pprof/profile" from /debug/pprof.
        var links = url.EndsWith('/') || path.Length == 0 ? "" : "./" + path[(path.LastIndexOf('/') + 1)..] + "/";
        (path, links) = (HtmlEncoder.Default.Encode(path), HtmlEncoder.Default.Encode(links));
        var rows = string.Concat(IndexRows.Where(r => on.HasFlag(r.Profile)).Select(r =>
        {
            var seconds = Math.Min(r.Seconds, maxSeconds);
            return $"""<tr><td><a href="{links}{r.Path}?seconds={seconds}">{r.Path}</a></td><td>{r.Description}, seconds={seconds}</td></tr>""" + "\n";
        }));
        // https+insecure: the development certificate of ASP.NET Core is one that Go does not trust.
        var address = (request.IsHttps ? request.Host.Host is "localhost" ? "https+insecure" : "https" : "http") + "://" + HtmlEncoder.Default.Encode(request.Host.ToUriComponent()) + path;
        var example = IndexRows.FirstOrDefault(r => on.HasFlag(r.Profile));
        var use = example.Path is null ? "" :
            $"<p>Use: <code>go tool pprof -http=: &quot;{address}/{example.Path}?seconds={Math.Min(example.Seconds, maxSeconds)}&quot;</code></p>\n" +
            "<p>Without Go: click a link above, then drop the downloaded file on <a href=\"https://www.speedscope.app\">speedscope.app</a> and choose Left Heavy.</p>";
        return $"""
            <!DOCTYPE html>
            <html><head><title>{path}</title></head><body>
            <h1>{path} (.NET)</h1>
            <table>
            {rows}</table>
            <p>At most seconds={maxSeconds}.</p>
            {use}
            </body></html>
            """;
    }
}
