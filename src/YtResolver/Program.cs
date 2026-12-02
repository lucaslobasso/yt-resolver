using System.Net;
using System.Security.Cryptography;
using System.Text;
using YtResolver;

var builder = WebApplication.CreateSlimBuilder(args);
var opts = Options.From(builder.Configuration);

// "*" listens on IPv6 and IPv4 together (IPv4 only where IPv6 is off, e.g. some containers).
builder.WebHost.UseUrls($"http://*:{opts.Port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ResolverJson.Default));
builder.Services.AddCors();
builder.Services.AddSingleton(opts);
builder.Services.AddSingleton<IResolver>(new Resolver(opts));
var mediaHttp = new HttpClient(new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.None,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    ConnectTimeout = TimeSpan.FromSeconds(10),
})
{ Timeout = Timeout.InfiniteTimeSpan };
builder.Services.AddSingleton(new MediaClient(mediaHttp));
builder.Services.AddSingleton(new MuxCache(opts, mediaHttp));

var app = builder.Build();

Console.WriteLine($"yt-resolver {Options.Version} on port {opts.Port}{(opts.Token is null ? "" : " (token required)")}");
if (!string.IsNullOrWhiteSpace(builder.Configuration["YTR_COOKIES"]) || !string.IsNullOrWhiteSpace(builder.Configuration["YTR_ACCOUNT_TOKEN"]))
    Console.WriteLine("  account mode was removed (2026-11-29): YTR_COOKIES and YTR_ACCOUNT_TOKEN are ignored");
// Checked in the background: a cold yt-dlp start can take seconds, and the service should answer at once.
string? ytdlpVersion = null;
_ = Resolver.Version(opts.YtDlp).ContinueWith(t =>
{
    ytdlpVersion = t.Result;
    Console.WriteLine(ytdlpVersion is null
        ? $"  WARNING: yt-dlp not found (\"{opts.YtDlp}\"). Install yt-dlp or set YTR_YTDLP."
        : $"  yt-dlp {ytdlpVersion}");
}, TaskScheduler.Default);

// The TV apps run from file:// and the Windows app from a local origin, so any origin may call.
app.UseCors(p => p.AllowAnyOrigin().WithMethods("GET", "HEAD", "OPTIONS").WithHeaders("Range", "X-Resolver-Token")
    .WithExposedHeaders("Content-Range", "Content-Length", "Accept-Ranges"));

if (opts.Token is { } token)
{
    var expected = Encoding.UTF8.GetBytes(token);
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path == "/health" || HttpMethods.IsOptions(ctx.Request.Method)) { await next(); return; }
        var given = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Resolver-Token"].ToString());
        if (CryptographicOperations.FixedTimeEquals(given, expected)) { await next(); return; }
        await Err(401, "missing or wrong X-Resolver-Token").ExecuteAsync(ctx);
    });
}

static IResult Err(int status, string why) => Results.Json(new ErrorResponse(why), ResolverJson.Default.ErrorResponse, statusCode: status);

// Every handler goes through here, so a YouTube hiccup becomes a clean 502, never a crash page.
static async Task<IResult> Guard(Func<Task<IResult>> f)
{
    try { return await f(); }
    catch (ResolveException e) { return Err(502, e.Message); }
}

app.MapGet("/health", () => Results.Text("ok"));

app.MapGet("/info", () => Results.Json(new InfoResponse("yt-resolver", Options.Version, ytdlpVersion), ResolverJson.Default.InfoResponse));

app.MapGet("/resolve/{id}", (IResolver r, string id, string? kind, string? q) => Guard(async () =>
{
    if (!Formats.IsVideoId(id)) return Err(400, "invalid id");
    var variant = Formats.Select(kind ?? "audio", q);
    if (variant is null) return Err(400, "kind must be audio or video, q must be low, 720, 1080 or 2160");
    // A single URL can only be a progressive stream, so video resolves to the low (format 18) one.
    var src = await r.Resolve(id, Formats.IsMuxed(variant.Value) ? Variant.Low : variant.Value);
    return Results.Json(new ResolveResponse(src.Url, src.Ext, src.Expires), ResolverJson.Default.ResolveResponse);
}));

app.MapGet("/search", (IResolver r, string? q, int? limit) => Guard(async () =>
{
    q = q?.Trim();
    if (string.IsNullOrEmpty(q) || q.Length > 200) return Err(400, "q must be 1-200 characters");
    var n = limit ?? 5;
    if (n is < 1 or > 20) return Err(400, "limit must be 1-20");
    return Results.Json(await r.Search(q, n), ResolverJson.Default.SearchItemArray);
}));

app.MapMethods("/stream/{id}", ["GET", "HEAD"], async (HttpContext ctx, IResolver r, MediaClient media, MuxCache cache, string id, string? kind, string? q) =>
{
    if (!Formats.IsVideoId(id)) { await Err(400, "invalid id").ExecuteAsync(ctx); return; }
    var variant = Formats.Select(kind ?? "audio", q);
    if (variant is null) { await Err(400, "kind must be audio or video, q must be low, 720, 1080 or 2160").ExecuteAsync(ctx); return; }
    try
    {
        // Muxed tiers are complete MP4 files (Content-Length, Range, moov first), built once and cached.
        // One that cannot be built falls back one tier at a time: 2160 -> 1080 -> 720 -> low.
        while (Formats.IsMuxed(variant.Value))
        {
            string path;
            try { path = await cache.Get(r, id, variant.Value); }
            catch (ResolveException e)
            {
                var lower = Formats.Lower(variant.Value)!.Value;
                Console.WriteLine($"{Formats.Label(variant.Value)} unavailable for {id} ({e.Message}), falling back to {Formats.Label(lower)}");
                variant = lower;
                continue;
            }
            if (ctx.RequestAborted.IsCancellationRequested) return;
            ctx.Response.Headers.CacheControl = "private, max-age=3600";
            await TypedResults.PhysicalFile(path, "video/mp4", enableRangeProcessing: true).ExecuteAsync(ctx);
            return;
        }
        await media.Proxy(ctx, r, id, variant.Value);
    }
    catch (ResolveException e) when (!ctx.Response.HasStarted)
    {
        // No tier has H.264 + AAC with sound (format 18 is the last one tried): say so instead of a bare 502.
        if (kind == "video" && Formats.IsFormatUnavailable(e.Message))
            await Err(422, "this video has no version with H.264 video and AAC audio").ExecuteAsync(ctx);
        else
            await Err(502, e.Message).ExecuteAsync(ctx);
    }
    catch (HttpRequestException e) when (!ctx.Response.HasStarted) { await Err(502, "media host unreachable: " + e.Message).ExecuteAsync(ctx); }
    catch (Exception) when (ctx.RequestAborted.IsCancellationRequested) { /* the player moved on */ }
});

app.MapFallback(() => Err(404, "not found"));

app.Run();

public partial class Program;
