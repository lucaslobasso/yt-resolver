namespace YtResolver;

public sealed record Options(int Port, string YtDlp, string Ffmpeg, string YtDlpClients, string? Token, string? Cookies = null, string? AccountToken = null)
{
    public const string Version = "0.2.0";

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
        var cookies = S(c, "YTR_COOKIES", "");
        var accountToken = S(c, "YTR_ACCOUNT_TOKEN", "");
        return new Options(
            port,
            S(c, "YTR_YTDLP", "yt-dlp"),
            S(c, "YTR_FFMPEG", "ffmpeg"),
            // yt-dlp's YouTube clients ("none" = yt-dlp's own choice). See Resolver.Args.
            S(c, "YTR_YTDLP_CLIENTS", "default,-tv_samsung,-tv,-tv_simply") is var cl && cl == "none" ? "" : cl,
            token.Length > 0 ? token : null,
            // Optional account: a Netscape cookies.txt, used only for requests that carry
            // X-Resolver-Account equal to YTR_ACCOUNT_TOKEN (see Account.cs).
            cookies.Length > 0 ? cookies : null,
            accountToken.Length > 0 ? accountToken : null);
    }
}
