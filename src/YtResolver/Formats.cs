using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtResolver;

/// <summary>What a request asks for. Audio, AudioLow and Low are single progressive URLs; Hd is a video and an audio URL.</summary>
public enum Variant { Audio, Low, Hd, AudioLow }

/// <summary>Pure logic: format selection, URL checks, search parsing. Kept free of I/O so tests need no yt-dlp.</summary>
public static partial class Formats
{
    // m4a (AAC) first: every target plays it, including Chromium 56 on Tizen 5.0. Opus/WebM is a last resort.
    internal const string AudioFormat = "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]/bestaudio";
    // ~48 kbps AAC (itag 139) for slow links; falls back to the lowest m4a, then the lowest audio of any kind.
    internal const string AudioLowFormat = "bestaudio[ext=m4a][abr<=64]/worstaudio[ext=m4a]/worstaudio";
    // Format 18: 360p progressive MP4 (avc1 + aac), one URL, plays on every TV. Fallback keeps other muxed mp4s.
    internal const string LowFormat = "18/best[ext=mp4][vcodec^=avc1][acodec^=mp4a][height<=480]";
    // Two URLs: best avc1 mp4 up to 720p, and m4a audio. ffmpeg muxes them.
    internal const string HdFormat = "bv*[vcodec^=avc1][height<=720][ext=mp4]+ba[ext=m4a]";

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
                return q switch { null or "" or "720" => Variant.Hd, "low" => Variant.Low, _ => null };
            default: return null;
        }
    }

    internal static string Format(Variant v) => v switch { Variant.Audio => AudioFormat, Variant.AudioLow => AudioLowFormat, Variant.Low => LowFormat, _ => HdFormat };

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
