using System.Collections.Concurrent;
using System.Diagnostics;

namespace YtResolver;

public sealed record Source(string Url, string Mime, string Ext, DateTimeOffset Expires);

/// <summary>Separate video and audio URLs (muxed by ffmpeg) and their codecs as yt-dlp names them.</summary>
public sealed record HdSource(string VideoUrl, string AudioUrl, DateTimeOffset Expires, string VideoCodec = "", string AudioCodec = "");

/// <summary>Thrown when yt-dlp could not find anything playable or searchable.</summary>
public sealed class ResolveException(string message) : Exception(message);

public interface IResolver
{
    Task<Source> Resolve(string id, Variant variant);
    Task<HdSource> ResolveHd(string id, Variant variant);
    Task<SearchItem[]> Search(string query, int limit);
    /// <summary>Drops the cached URL after the host refused it; the next resolve uses yt-dlp's plain defaults.</summary>
    void Forget(string id, Variant variant);
}

/// <summary>
/// Finds stream URLs with yt-dlp. YouTube changes how stream URLs are protected every few weeks
/// (signatures, "n" throttling, PO tokens); yt-dlp keeps up with that, so this service does not
/// try to. Results are cached until shortly before the URL expires.
/// </summary>
public sealed class Resolver(Options opts) : IResolver
{
    readonly TtlCache<Source> cache = new(2000);
    readonly TtlCache<HdSource> hdCache = new(500);
    readonly TtlCache<SearchItem[]> searches = new(500);
    readonly SemaphoreSlim slots = new(4);
    // Streams whose URL was refused once: the next resolve uses yt-dlp's plain defaults instead.
    readonly ConcurrentDictionary<string, bool> fallback = new();

    internal static string Key(string id, Variant v) => id + "|" + v;

    static TimeSpan Ttl(DateTimeOffset expires)
    {
        var left = expires - DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        return left > TimeSpan.Zero ? left : TimeSpan.FromMinutes(1);
    }

    public Task<Source> Resolve(string id, Variant variant) =>
        cache.Get(Key(id, variant), () => RunSingle(id, variant), s => Ttl(s.Expires));

    public Task<HdSource> ResolveHd(string id, Variant variant) =>
        hdCache.Get(Key(id, variant), () => RunPair(id, variant), s => Ttl(s.Expires));

    public Task<SearchItem[]> Search(string query, int limit) =>
        searches.Get(limit + "|" + query.ToLowerInvariant(), () => RunSearch(query, limit), _ => TimeSpan.FromHours(1));

    public void Forget(string id, Variant variant)
    {
        var key = Key(id, variant);
        cache.Forget(key);
        hdCache.Forget(key);
        fallback[key] = true;
    }

    /// <summary>
    /// The yt-dlp arguments for one attempt. With a JavaScript runtime (Deno) installed, yt-dlp
    /// prefers YouTube's TV clients, and on 2026-11-18 their URLs were refused (403) to anyone
    /// but yt-dlp's own downloader. The other default clients give URLs that play from any HTTP
    /// client, so the TV ones are left out unless a URL was refused once.
    /// </summary>
    internal static List<string> Args(string id, Variant variant, string clients, bool plainDefaults)
    {
        var args = new List<string> { "-f", Formats.Format(variant), "--no-playlist", "--no-warnings", "--quiet" };
        // Format 18 is not offered by the clients that remain once the TV ones are excluded (checked
        // 2026-11-20); the mweb client still has it and its URLs download from any HTTP client.
        if (!plainDefaults && clients.Length > 0 && variant == Variant.Low) clients += ",mweb";
        if (!plainDefaults && clients.Length > 0) { args.Add("--extractor-args"); args.Add("youtube:player_client=" + clients); }
        // Muxed: the video URL, the audio URL, then both codecs (checked before anything is downloaded).
        if (Formats.IsMuxed(variant)) args.AddRange(["--print", "urls", "--print", "vcodec", "--print", "acodec"]);
        else args.AddRange(["--print", "url", "--print", "ext"]);
        var host = variant is Variant.Audio or Variant.AudioLow ? "https://music.youtube.com/watch?v=" : "https://www.youtube.com/watch?v=";
        args.AddRange(["--", host + id]);
        return args;
    }

    async Task<Source> RunSingle(string id, Variant variant)
    {
        var plain = fallback.TryRemove(Key(id, variant), out _);
        var lines = await Run(Args(id, variant, opts.YtDlpClients, plain));
        if (lines.Length < 2) throw new ResolveException("yt-dlp returned no stream");
        return ToSource(lines[0], lines[1], variant);
    }

    async Task<HdSource> RunPair(string id, Variant variant)
    {
        var plain = fallback.TryRemove(Key(id, variant), out _);
        return ParsePair(await Run(Args(id, variant, opts.YtDlpClients, plain)));
    }

    /// <summary>Reads the muxed print: video URL, audio URL, vcodec, acodec.</summary>
    internal static HdSource ParsePair(string[] lines)
    {
        if (lines.Length < 2) throw new ResolveException("yt-dlp returned no separate video and audio");
        var v = Formats.MediaUri(lines[0]);
        var a = Formats.MediaUri(lines[1]);
        if (v is null || a is null) throw new ResolveException("yt-dlp returned an unexpected URL");
        var fallbackExpiry = DateTimeOffset.UtcNow.AddHours(5);
        var exp = new[] { Formats.ParseExpire(v) ?? fallbackExpiry, Formats.ParseExpire(a) ?? fallbackExpiry }.Min();
        return new HdSource(lines[0], lines[1], exp, lines.Length > 2 ? lines[2] : "", lines.Length > 3 ? lines[3] : "");
    }

    internal static Source ToSource(string url, string ext, Variant variant)
    {
        var uri = Formats.MediaUri(url) ?? throw new ResolveException("yt-dlp returned an unexpected URL");
        var expires = Formats.ParseExpire(uri) ?? DateTimeOffset.UtcNow.AddHours(5);
        return new Source(url, Formats.Mime(ext, variant is not (Variant.Audio or Variant.AudioLow)), ext, expires);
    }

    internal static List<string> SearchArgs(string query, int limit)
    {
        var args = new List<string> { $"ytsearch{limit}:{query}", "--flat-playlist", "-J", "--no-warnings", "--quiet" };
        return args;
    }

    async Task<SearchItem[]> RunSearch(string query, int limit)
    {
        var text = await RunText(SearchArgs(query, limit));
        try { return Formats.ParseSearch(text); }
        catch (System.Text.Json.JsonException) { throw new ResolveException("yt-dlp returned unreadable search results"); }
    }

    async Task<string[]> Run(List<string> args) =>
        (await RunText(args)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Runs yt-dlp (at most 4 at once, 40 s each) and returns stdout.</summary>
    async Task<string> RunText(List<string> args)
    {
        await slots.WaitAsync();
        try
        {
            var psi = new ProcessStartInfo(opts.YtDlp)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            Process p;
            try { p = Process.Start(psi) ?? throw new ResolveException("could not start yt-dlp"); }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new ResolveException($"yt-dlp was not found (\"{opts.YtDlp}\"). Install it or set YTR_YTDLP.");
            }
            using (p)
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                try { await p.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch { /* already gone */ }
                    throw new ResolveException("yt-dlp timed out");
                }
                var output = await outTask;
                var err = (await errTask).Trim();
                if (p.ExitCode != 0)
                    throw new ResolveException(err.Length > 0 ? FirstLine(err) : $"yt-dlp exited with {p.ExitCode}");
                return output;
            }
        }
        finally { slots.Release(); }
    }

    static string FirstLine(string s)
    {
        var line = s.Split('\n')[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }

    /// <summary>The configured yt-dlp's version, or null when it cannot be started. Checked once at startup for the log and /info.</summary>
    public static async Task<string?> Version(string ytdlp)
    {
        try
        {
            var psi = new ProcessStartInfo(ytdlp) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = await p.StandardOutput.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await p.WaitForExitAsync(timeout.Token);
            return p.ExitCode == 0 ? output.Trim() : null;
        }
        catch { return null; }
    }
}
