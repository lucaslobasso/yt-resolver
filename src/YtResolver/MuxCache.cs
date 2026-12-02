using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace YtResolver;

/// <summary>
/// Builds the muxed tiers (720p, 1080p, 2160p) as complete MP4 files on disk, so they are served
/// like any file: Content-Length, Range (seeking), a real duration, and the moov box first
/// (faststart). A live fragmented MP4 piped from ffmpeg (no length, no Range, no duration) shows
/// one frame and stalls on Samsung's TV player, which is why this exists.
///
/// The video and audio files are fetched by HTTP Range in parallel chunks (googlevideo throttles a
/// plain unranged GET to about playback speed), then ffmpeg copies them into one file (no
/// transcode). Concurrent requests for the same video share one build; finished files stay cached
/// up to <see cref="Options.CacheBytes"/>, least recently used first out.
/// </summary>
public sealed class MuxCache
{
    // Chunk size and parallel chunks per file. 4 MB ranges download at full speed from googlevideo.
    internal const long Chunk = 4 * 1024 * 1024;
    const int ParallelChunks = 6;
    static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    readonly Options opts;
    readonly HttpClient http;
    readonly string dir;
    readonly ConcurrentDictionary<string, Lazy<Task<string>>> building = new();
    // At most two builds download at once; more would only split the bandwidth.
    readonly SemaphoreSlim slots = new(2);

    public MuxCache(Options opts, HttpClient http)
    {
        this.opts = opts;
        this.http = http;
        dir = opts.CacheDir;
        Directory.CreateDirectory(dir);
        // Partial files of a previous run are useless; finished ones are kept.
        foreach (var f in Directory.EnumerateFiles(dir, "*.part")) TryDelete(f);
    }

    /// <summary>The finished file for this video and tier, building it first if needed. Throws ResolveException when the tier cannot be built.</summary>
    public async Task<string> Get(IResolver resolver, string id, Variant variant)
    {
        var path = Path.Combine(dir, Formats.CacheName(id, variant));
        if (File.Exists(path)) { Touch(path); return path; }
        var key = Resolver.Key(id, variant);
        var lazy = building.GetOrAdd(key, _ => new Lazy<Task<string>>(() => BuildOnce(key, resolver, id, variant, path)));
        return await lazy.Value;
    }

    async Task<string> BuildOnce(string key, IResolver resolver, string id, Variant variant, string path)
    {
        try
        {
            await slots.WaitAsync();
            try
            {
                if (File.Exists(path)) { Touch(path); return path; }
                using var timeout = new CancellationTokenSource(BuildTimeout);
                var began = Stopwatch.StartNew();
                await Build(resolver, id, variant, path, timeout.Token);
                Console.WriteLine($"built {Formats.Label(variant)} for {id}: {new FileInfo(path).Length / 1024 / 1024} MB in {began.Elapsed.TotalSeconds:0.0} s");
                Evict(path);
                return path;
            }
            catch (OperationCanceledException) { throw new ResolveException("building the video took too long"); }
            finally { slots.Release(); }
        }
        finally { building.TryRemove(key, out _); }
    }

    async Task Build(IResolver resolver, string id, Variant variant, string path, CancellationToken ct)
    {
        var video = path + ".v.part";
        var audio = path + ".a.part";
        var output = path + ".mp4.part";
        try
        {
            // One re-resolve when the media host refuses a URL (expired, or refused to this client).
            for (var attempt = 0; ; attempt++)
            {
                var src = await resolver.ResolveHd(id, variant);
                if (Formats.PairProblem(variant, src.VideoCodec, src.AudioCodec) is { } problem)
                    throw new ResolveException($"{Formats.Label(variant)} for {id}: {problem}");
                try
                {
                    await Task.WhenAll(Download(src.VideoUrl, video, ct), Download(src.AudioUrl, audio, ct));
                    break;
                }
                catch (MediaStatusException e) when (attempt == 0 && e.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    Console.WriteLine($"media host answered {(int)e.Status} for {id} {Formats.Label(variant)}, resolving again");
                    resolver.Forget(id, variant);
                }
            }
            await Mux(video, audio, output, ct);
            File.Move(output, path, overwrite: true);
        }
        catch (MediaStatusException e) { throw new ResolveException($"media host answered {(int)e.Status}"); }
        catch (HttpRequestException e) { throw new ResolveException("media host unreachable: " + e.Message); }
        catch (IOException e) { throw new ResolveException("could not write the video: " + e.Message); }
        finally
        {
            TryDelete(video);
            TryDelete(audio);
            TryDelete(output);
        }
    }

    /// <summary>The ffmpeg arguments: copy both streams (no transcode), video and audio both required, moov first.</summary>
    internal static IEnumerable<string> MuxArgs(string video, string audio, string output) =>
    [
        "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
        "-i", video, "-i", audio,
        "-map", "0:v:0", "-map", "1:a:0", "-c", "copy",
        "-movflags", "+faststart", "-f", "mp4", output,
    ];

    async Task Mux(string video, string audio, string output, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(opts.Ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in MuxArgs(video, audio, output)) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new ResolveException("could not start ffmpeg"); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ResolveException($"ffmpeg was not found (\"{opts.Ffmpeg}\"). Install it or set YTR_FFMPEG.");
        }
        using (p)
        {
            var outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await p.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { /* already gone */ }
                throw;
            }
            await outTask;
            var err = (await errTask).Trim();
            if (p.ExitCode != 0)
                throw new ResolveException("ffmpeg could not mux the video: " + (err.Length > 200 ? err[..200] : err));
        }
    }

    /// <summary>Downloads one googlevideo URL into a file: the first chunk tells the size, the rest come in parallel ranges.</summary>
    async Task Download(string url, string path, CancellationToken ct)
    {
        if (Formats.MediaUri(url) is null) throw new ResolveException("yt-dlp returned an unexpected URL");
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        var (total, firstLength) = await FetchFirst(url, file, ct);
        if (total is not long size) return; // the host sent the whole file at once
        file.SetLength(size);
        await Parallel.ForEachAsync(Formats.Chunks(size, firstLength, Chunk),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelChunks, CancellationToken = ct },
            async (range, token) =>
            {
                var bytes = await FetchRange(url, range.Start, range.End, token);
                await RandomAccess.WriteAsync(file.SafeFileHandle, bytes, range.Start, token);
            });
    }

    /// <summary>Writes the first chunk at offset 0. Returns the full size (null when the host answered 200 with everything) and the bytes written.</summary>
    async Task<(long? total, long written)> FetchFirst(string url, FileStream file, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Range", $"bytes=0-{Chunk - 1}");
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.OK)) throw new MediaStatusException(res.StatusCode);
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        await body.CopyToAsync(file, 256 * 1024, ct);
        await file.FlushAsync(ct);
        var written = file.Position;
        if (res.StatusCode == HttpStatusCode.OK) return (null, written);
        var total = res.Content.Headers.ContentRange?.Length ?? throw new ResolveException("media host sent no size");
        if (written != Math.Min(Chunk, total)) throw new ResolveException("media host sent a short chunk");
        return (total, written);
    }

    async Task<byte[]> FetchRange(string url, long start, long end, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Range", $"bytes={start}-{end}");
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        if (res.StatusCode != HttpStatusCode.PartialContent) throw new MediaStatusException(res.StatusCode);
        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length != end - start + 1) throw new ResolveException("media host sent a short chunk");
        return bytes;
    }

    /// <summary>Marks a file as just used (eviction drops the least recently used first).</summary>
    static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { /* gone meanwhile */ }
    }

    /// <summary>Keeps the cache under its size limit; the file just built always stays.</summary>
    void Evict(string keep)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var f in Formats.Evictable(files.Select(f => (f.FullName, f.Length)).ToList(), opts.CacheBytes, keep))
                TryDelete(f);
        }
        catch (IOException) { /* best effort */ }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { /* in use or gone */ } catch (UnauthorizedAccessException) { /* not ours */ }
    }
}

/// <summary>The media host answered a status other than the expected one.</summary>
public sealed class MediaStatusException(HttpStatusCode status) : Exception($"media host answered {(int)status}")
{
    public HttpStatusCode Status { get; } = status;
}
