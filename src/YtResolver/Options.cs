namespace YtResolver;

public sealed record Options(int Port, string YtDlp, string Ffmpeg, string YtDlpClients, string? Token, string CacheDir, long CacheBytes)
{
    public const string Version = "0.4.0";

    public static Options From(IConfiguration c)
    {
        static string S(IConfiguration c, string key, string fallback)
        {
            var v = c[key];
            return string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
        }

        var portText = S(c, "YTR_PORT", "7340");
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException($"YTR_PORT must be a port number, got \"{portText}\".");

        var token = S(c, "YTR_TOKEN", "");
        var cacheText = S(c, "YTR_CACHE_MB", "2048");
        if (!long.TryParse(cacheText, out var cacheMb) || cacheMb < 100)
            throw new InvalidOperationException($"YTR_CACHE_MB must be a number of megabytes (100 or more), got \"{cacheText}\".");
        return new Options(
            port,
            S(c, "YTR_YTDLP", "yt-dlp"),
            S(c, "YTR_FFMPEG", "ffmpeg"),
            // yt-dlp's YouTube clients ("none" = yt-dlp's own choice). See Resolver.Args.
            S(c, "YTR_YTDLP_CLIENTS", "default,-tv_samsung,-tv,-tv_simply") is var cl && cl == "none" ? "" : cl,
            token.Length > 0 ? token : null,
            // Muxed videos (720p, 1080p, 2160p) are built as files here (MuxCache).
            S(c, "YTR_CACHE_DIR", Path.Combine(Path.GetTempPath(), "yt-resolver")),
            cacheMb * 1024 * 1024);
    }
}
