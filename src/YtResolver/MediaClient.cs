using System.Net;
using System.Text.RegularExpressions;

namespace YtResolver;

/// <summary>
/// Streams audio or progressive video to the player. Going through the service (instead of handing
/// the player the googlevideo URL) means: no CORS trouble on the TV, Range requests for seeking
/// always work, and an expired URL is renewed transparently.
/// </summary>
public sealed partial class MediaClient(HttpClient http)
{
    // googlevideo serves big unranged requests slowly; ask in chunks no larger than this.
    internal const long MaxChunk = 4 * 1024 * 1024;

    [GeneratedRegex(@"^bytes=(\d{1,15})-(\d{0,15})$")]
    private static partial Regex RangeRe();

    /// <summary>
    /// The range to fetch upstream for a client's Range header. An open-ended range ("bytes=N-") is
    /// capped to <see cref="MaxChunk"/>; players then ask for the rest as they play.
    /// </summary>
    internal static (long start, long? end)? ParseRange(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        var m = RangeRe().Match(header.Trim());
        if (!m.Success) return null;
        var start = long.Parse(m.Groups[1].Value);
        long? end = m.Groups[2].Value.Length > 0 ? long.Parse(m.Groups[2].Value) : null;
        if (end is not null && end < start) return null;
        return (start, end);
    }

    public async Task Proxy(HttpContext ctx, IResolver resolver, string id, Variant variant, bool account = false)
    {
        var range = ParseRange(ctx.Request.Headers.Range.ToString());
        var head = HttpMethods.IsHead(ctx.Request.Method);

        for (var attempt = 0; ; attempt++)
        {
            var src = await resolver.Resolve(id, variant, account);
            var start = range?.start ?? 0;
            var end = range?.end ?? start + MaxChunk - 1;
            if (end - start + 1 > MaxChunk) end = start + MaxChunk - 1;

            using var req = new HttpRequestMessage(HttpMethod.Get, src.Url);
            req.Headers.TryAddWithoutValidation("Range", $"bytes={start}-{end}");
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);

            if (!res.IsSuccessStatusCode)
            {
                var client = System.Web.HttpUtility.ParseQueryString(new Uri(src.Url).Query)["c"];
                Console.WriteLine($"media host answered {(int)res.StatusCode} for {id} {variant} (client {client}, bytes={start}-{end}, attempt {attempt + 1})");
            }

            // Expired or revoked URL: resolve again once.
            if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound && attempt == 0)
            {
                resolver.Forget(id, variant, account);
                continue;
            }
            if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                ctx.Response.StatusCode = 416;
                if (res.Content.Headers.ContentRange?.Length is long len) ctx.Response.Headers.ContentRange = $"bytes */{len}";
                return;
            }
            if (res.StatusCode != HttpStatusCode.PartialContent && res.StatusCode != HttpStatusCode.OK)
                throw new ResolveException($"media host answered {(int)res.StatusCode}");

            var total = res.Content.Headers.ContentRange?.Length;
            var gotFrom = res.Content.Headers.ContentRange?.From ?? 0;
            var gotTo = res.Content.Headers.ContentRange?.To;
            var length = res.Content.Headers.ContentLength;

            var h = ctx.Response.Headers;
            h.AcceptRanges = "bytes";
            h.CacheControl = "private, max-age=3600";
            ctx.Response.ContentType = src.Mime;
            if (res.StatusCode == HttpStatusCode.OK)
            {
                // The host ignored the range and sent the whole file.
                if (range is not null && range.Value.start > 0) throw new ResolveException("media host does not support seeking");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = length;
            }
            else if (range is null && total is long whole && gotFrom == 0 && gotTo == whole - 1)
            {
                // The client asked for everything and it fit in one chunk: a plain 200.
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = whole;
            }
            else if (range is null && total is long all)
            {
                // The client asked for everything but it is bigger than a chunk. Answer 206 with the
                // first chunk: media elements handle that and fetch the rest by Range.
                ctx.Response.StatusCode = 206;
                h.ContentRange = $"bytes {gotFrom}-{gotTo}/{all}";
                ctx.Response.ContentLength = length;
            }
            else
            {
                ctx.Response.StatusCode = 206;
                if (total is not null) h.ContentRange = $"bytes {gotFrom}-{gotTo}/{total}";
                ctx.Response.ContentLength = length;
            }

            if (head) return;
            await using var body = await res.Content.ReadAsStreamAsync(ctx.RequestAborted);
            await body.CopyToAsync(ctx.Response.Body, 64 * 1024, ctx.RequestAborted);
            return;
        }
    }
}
