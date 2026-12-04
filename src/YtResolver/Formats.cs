using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtResolver;

/// <summary>What a request asks for. Audio, AudioLow and Low are single progressive URLs; Hd (720p), Hd1080 and Uhd (2160p) are a video and an audio file muxed by ffmpeg into a cached MP4.</summary>
public enum Variant { Audio, Low, Hd, AudioLow, Hd1080, Uhd }

/// <summary>Pure logic: format selection, URL checks, search parsing. Kept free of I/O so tests need no yt-dlp.</summary>
public static partial class Formats
{
    // m4a (AAC) first: every target plays it, including Chromium 56 on Tizen 5.0. Opus/WebM is a last resort.
    internal const string AudioFormat = "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]/bestaudio";
    // ~48 kbps AAC (itag 139) for slow links; falls back to the lowest m4a, then the lowest audio of any kind.
    internal const string AudioLowFormat = "bestaudio[ext=m4a][abr<=64]/worstaudio[ext=m4a]/worstaudio";
    // Format 18: 360p progressive MP4 (avc1 + aac), one URL, plays on every TV. Fallback keeps other muxed mp4s.
    internal const string LowFormat = "18/best[ext=mp4][vcodec^=avc1][acodec^=mp4a][height<=480]";
    // The muxed tiers download two DASH files (video, m4a audio) by HTTP Range and mux them into one
    // complete MP4 (moov first). Only plain https formats, never HLS (m3u8), so the ranged download works.
    // 720p: H.264 (avc1) + AAC (m4a), what every TV plays, including Tizen 5.0.
    internal const string HdFormat = "bv*[vcodec^=avc1][height<=720][ext=mp4][protocol=https]+ba[ext=m4a][protocol=https]";

    // 1080p: avc1 tops out at 1080p on YouTube, so this stays H.264 + AAC like the 720p tier.
    internal const string Hd1080Format = "bv*[vcodec^=avc1][height<=1080][ext=mp4][protocol=https]+ba[ext=m4a][protocol=https]";
    // 2160p: only VP9 or AV1 exist above 1080p; VP9 is copied from its webm into mp4 with AAC audio.
    // yt-dlp names the https (webm) VP9 "vp9" and the HLS one "vp09.*", hence the regex.
    // Not for Tizen 5.0 (Terminal asks for 1080 there).
    internal const string UhdFormat = "bv*[vcodec~='^vp0?9'][height<=2160][protocol=https]+ba[ext=m4a][protocol=https]";

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoRe();

    public static bool IsVideoId(string s) => VideoRe().IsMatch(s);

    /// <summary>Maps kind and q to a variant. Null means the combination is invalid.</summary>
    internal static Variant? Select(string? kind, string? q)
    {
        switch (kind)
        {
            case "audio": return q == "low" ? Variant.AudioLow : Variant.Audio;
            case "video":
                return q switch { null or "" or "720" => Variant.Hd, "1080" => Variant.Hd1080, "2160" => Variant.Uhd, "low" => Variant.Low, _ => null };
            default: return null;
        }
    }

    internal static string Format(Variant v) => v switch { Variant.Audio => AudioFormat, Variant.AudioLow => AudioLowFormat, Variant.Low => LowFormat, Variant.Hd1080 => Hd1080Format, Variant.Uhd => UhdFormat, _ => HdFormat };

    /// <summary>True for the tiers that need a video and an audio URL muxed by ffmpeg.</summary>
    internal static bool IsMuxed(Variant v) => v is Variant.Hd or Variant.Hd1080 or Variant.Uhd;

    /// <summary>The next tier down when one is unavailable: 2160 to 1080 to 720 to low. Null at the bottom or for non-video variants.</summary>
    internal static Variant? Lower(Variant v) => v switch { Variant.Uhd => Variant.Hd1080, Variant.Hd1080 => Variant.Hd, Variant.Hd => Variant.Low, _ => null };

    internal static string Label(Variant v) => v switch { Variant.Uhd => "2160p", Variant.Hd1080 => "1080p", Variant.Hd => "720p", _ => v.ToString() };

    /// <summary>H.264 video, as yt-dlp names it (avc1.*).</summary>
    internal static bool IsH264(string? vcodec) => vcodec is not null && vcodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase);

    /// <summary>AAC audio, as yt-dlp names it (mp4a.*).</summary>
    internal static bool IsAac(string? acodec) => acodec is not null && acodec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why the picked pair cannot be served for this tier, or null when it can. Every tier needs AAC audio
    /// (Tizen 5.0 does not play Opus); the 720p and 1080p tiers also need H.264 video.
    /// </summary>
    internal static string? PairProblem(Variant v, string? vcodec, string? acodec)
    {
        if (!IsAac(acodec)) return $"audio is {(string.IsNullOrEmpty(acodec) ? "missing" : acodec)}, not AAC";
        if (v is Variant.Hd or Variant.Hd1080 && !IsH264(vcodec)) return $"video is {(string.IsNullOrEmpty(vcodec) ? "missing" : vcodec)}, not H.264";
        return null;
    }

    /// <summary>yt-dlp's answer when no format matches the selector (the video has no such stream).</summary>
    internal static bool IsFormatUnavailable(string message) =>
        message.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase);

    /// <summary>The byte ranges (inclusive) a file of <paramref name="total"/> bytes is fetched in, after the first chunk.</summary>
    internal static List<(long Start, long End)> Chunks(long total, long first, long size)
    {
        var list = new List<(long, long)>();
        for (var start = first; start < total; start += size) list.Add((start, Math.Min(start + size, total) - 1));
        return list;
    }

    /// <summary>The cache file name of a muxed tier (the id is already validated, so it is a safe file name).</summary>
    internal static string CacheName(string id, Variant v) => $"{id}.{Label(v)}.mp4";

    /// <summary>
    /// Cache files to delete so the rest fits in <paramref name="maxBytes"/>. <paramref name="newestFirst"/> is
    /// ordered by last use; older files go first, and <paramref name="keep"/> (the file just built) always stays.
    /// </summary>
    internal static List<string> Evictable(IReadOnlyList<(string Path, long Length)> newestFirst, long maxBytes, string keep)
    {
        var drop = new List<string>();
        long sum = newestFirst.Where(f => f.Path == keep).Sum(f => f.Length);
        foreach (var (path, length) in newestFirst)
        {
            if (path == keep) continue;
            if (sum + length <= maxBytes) sum += length;
            else drop.Add(path);
        }
        return drop;
    }

    /// <summary>The proxy only ever fetches from YouTube's media hosts.</summary>
    internal static bool IsYouTubeMedia(string host) =>
        host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>A usable https googlevideo URL, or null.</summary>
    internal static Uri? MediaUri(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && IsYouTubeMedia(uri.Host) ? uri : null;

    /// <summary>googlevideo URLs carry their own expiry as a unix timestamp; null when absent.</summary>
    internal static DateTimeOffset? ParseExpire(Uri uri)
    {
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        return long.TryParse(query["expire"], NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
    }

    internal static string Mime(string ext, bool video) => ext switch
    {
        "m4a" => "audio/mp4",
        "mp4" => video ? "video/mp4" : "audio/mp4",
        "webm" => video ? "video/webm" : "audio/webm",
        "mp3" => "audio/mpeg",
        _ => "application/octet-stream",
    };

    /// <summary>Reads yt-dlp's flat-playlist JSON (-J) into search items. Entries without an id are skipped.</summary>
    internal static SearchItem[] ParseSearch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SearchItem>();
        foreach (var e in entries.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var id = Str(e, "id");
            if (id is null || !IsVideoId(id)) continue;
            var channel = Str(e, "channel") ?? Str(e, "uploader") ?? "";
            var dur = e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var secs) ? (int)Math.Round(secs) : 0;
            list.Add(new SearchItem(id, Str(e, "title") ?? "", channel, dur));
        }
        return list.ToArray();
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
