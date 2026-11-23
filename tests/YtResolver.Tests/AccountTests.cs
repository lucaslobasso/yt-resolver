using Microsoft.AspNetCore.Http;

namespace YtResolver.Tests;

public class AccountTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "ytr-tests-" + Guid.NewGuid().ToString("N"));
    readonly string cookies;

    public AccountTests()
    {
        Directory.CreateDirectory(dir);
        cookies = Path.Combine(dir, "cookies.txt");
    }

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { /* temp */ }
    }

    static Options Opts(string? cookies, string? token) => new(7340, "yt-dlp", "ffmpeg", "default", null, cookies, token);

    static HttpContext Request(string? account)
    {
        var ctx = new DefaultHttpContext();
        if (account is not null) ctx.Request.Headers[Account.Header] = account;
        return ctx;
    }

    [Fact]
    public void Args_carry_cookies_only_for_account_requests()
    {
        var anon = Resolver.Args("dQw4w9WgXcQ", Variant.Audio, "default", false);
        Assert.DoesNotContain("--cookies", anon);
        var acct = Resolver.Args("dQw4w9WgXcQ", Variant.Hd, "default", false, "/tmp/copy.txt");
        Assert.Equal("/tmp/copy.txt", acct[acct.IndexOf("--cookies") + 1]);
        Assert.True(acct.IndexOf("--cookies") < acct.IndexOf("--"), "options go before --");
        Assert.DoesNotContain("--cookies", Resolver.SearchArgs("daft punk", 5));
        Assert.Contains("--cookies", Resolver.SearchArgs("daft punk", 5, "/tmp/copy.txt"));
    }

    [Fact]
    public void Account_and_anonymous_results_are_cached_apart()
    {
        Assert.NotEqual(Resolver.Key("dQw4w9WgXcQ", Variant.Audio, true), Resolver.Key("dQw4w9WgXcQ", Variant.Audio));
        Assert.NotEqual(Resolver.Key("dQw4w9WgXcQ", Variant.Hd, true), Resolver.Key("dQw4w9WgXcQ", Variant.Audio, true));
        Assert.Equal("dQw4w9WgXcQ|Audio", Resolver.Key("dQw4w9WgXcQ", Variant.Audio));
    }

    [Fact]
    public void The_header_must_match_the_token_and_cookies_must_be_configured()
    {
        Assert.True(Account.Matches("s3cret", "s3cret"));
        Assert.False(Account.Matches("s3cre", "s3cret"));
        Assert.False(Account.Matches("", "s3cret"));
        Assert.False(Account.Matches("S3CRET", "s3cret"));

        var on = new Account(Opts(cookies, "s3cret"));
        Assert.True(on.Requested(Request("s3cret")));
        Assert.False(on.Requested(Request("wrong")));
        Assert.False(on.Requested(Request(null)));
        // Without cookies or without a token, the header does nothing: anonymous as before.
        Assert.False(new Account(Opts(null, "s3cret")).Requested(Request("s3cret")));
        Assert.False(new Account(Opts(cookies, null)).Requested(Request("")));
    }

    [Fact]
    public void Info_reports_missing_configured_and_expired()
    {
        Assert.Equal("missing", new Account(Opts(null, null)).State);
        var a = new Account(Opts(cookies, "s3cret"));
        Assert.Equal("missing", a.State); // the file is not there yet
        File.WriteAllText(cookies, "# Netscape HTTP Cookie File\n");
        Assert.Equal("configured", a.State);
        Assert.False(a.Failed("ERROR: [youtube] x: HTTP Error 403: Forbidden"));
        Assert.Equal("configured", a.State);
        Assert.True(a.Failed("ERROR: [youtube] dQw4w9WgXcQ: Sign in to confirm you're not a bot. Use --cookies-from-browser or --cookies"));
        Assert.Equal("expired", a.State);
        a.Ok();
        Assert.Equal("configured", a.State);
        Assert.True(Account.IsSignInError("The provided YouTube account cookies are no longer valid"));
    }

    [Fact]
    public void Each_run_gets_a_copy_and_the_mounted_file_stays_untouched()
    {
        File.WriteAllText(cookies, "original");
        var a = new Account(Opts(cookies, "s3cret"));
        var copy = a.Copy();
        try
        {
            Assert.NotEqual(cookies, copy);
            Assert.Equal("original", File.ReadAllText(copy));
            File.WriteAllText(copy, "rotated by yt-dlp");
            Assert.Equal("original", File.ReadAllText(cookies));
        }
        finally { File.Delete(copy); }
    }
}
