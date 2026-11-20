using System.Diagnostics;

namespace YtResolver;

/// <summary>
/// Streams a 720p video: ffmpeg copies the separate avc1 video and m4a audio streams into one
/// fragmented MP4 on stdout. No Content-Length and no Range (the length is unknown up front).
/// </summary>
public sealed class Muxer(Options opts)
{
    internal static IEnumerable<string> Args(HdSource src) =>
    [
        "-hide_banner", "-loglevel", "error", "-nostdin",
        "-i", src.VideoUrl, "-i", src.AudioUrl,
        "-map", "0:v:0", "-map", "1:a:0", "-c", "copy",
        "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "pipe:1",
    ];

    /// <summary>
    /// Starts ffmpeg and waits for its first bytes. False means ffmpeg produced nothing (refused URL,
    /// missing ffmpeg), so the caller can retry or fall back before any response header was sent.
    /// </summary>
    public async Task<bool> Stream(HttpContext ctx, HdSource src)
    {
        var psi = new ProcessStartInfo(opts.Ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in Args(src)) psi.ArgumentList.Add(a);

        Process p;
        try { p = Process.Start(psi) ?? throw new ResolveException("could not start ffmpeg"); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ResolveException($"ffmpeg was not found (\"{opts.Ffmpeg}\"). Install it or set YTR_FFMPEG.");
        }
        using (p)
        {
            // Drain stderr so ffmpeg never blocks on a full pipe; keep the first line for the log.
            var errTask = p.StandardError.ReadToEndAsync();
            // The client leaving (or the app stopping) kills ffmpeg, which closes its upstream connections.
            using var reg = ctx.RequestAborted.Register(() => { try { p.Kill(true); } catch { /* already gone */ } });
            try
            {
                var stdout = p.StandardOutput.BaseStream;
                var buffer = new byte[64 * 1024];
                var first = await stdout.ReadAsync(buffer, ctx.RequestAborted);
                if (first == 0)
                {
                    try { p.Kill(true); } catch { /* already gone */ }
                    var err = (await errTask).Trim();
                    Console.WriteLine("ffmpeg produced no output: " + (err.Length > 200 ? err[..200] : err));
                    return false;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "video/mp4";
                ctx.Response.Headers.CacheControl = "no-store";
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, first), ctx.RequestAborted);
                await stdout.CopyToAsync(ctx.Response.Body, 64 * 1024, ctx.RequestAborted);
                return true;
            }
            finally
            {
                try { if (!p.HasExited) p.Kill(true); } catch { /* already gone */ }
            }
        }
    }
}
