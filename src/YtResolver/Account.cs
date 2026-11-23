using System.Security.Cryptography;
using System.Text;

namespace YtResolver;

/// <summary>
/// Account mode: a request resolves with the configured cookies (YTR_COOKIES) only when it carries
/// the header X-Resolver-Account equal to YTR_ACCOUNT_TOKEN. Everything else is anonymous, exactly
/// as without an account. The cookies file is never written (yt-dlp gets a temporary copy per run)
/// and its contents are never logged.
/// </summary>
public sealed class Account(Options opts)
{
    public const string Header = "X-Resolver-Account";

    volatile bool expired;

    /// <summary>Both the cookies file and the token are configured.</summary>
    public bool Enabled => opts.Cookies is not null && opts.AccountToken is not null;

    /// <summary>Whether this request asked for the account with the right token (constant-time compare).</summary>
    public bool Requested(HttpContext ctx) =>
        Enabled && Matches(ctx.Request.Headers[Header].ToString(), opts.AccountToken!);

    internal static bool Matches(string given, string expected) =>
        given.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    /// <summary>For /info: "missing" (not configured, or no cookies file), "configured", or "expired".</summary>
    public string State => !Enabled || !File.Exists(opts.Cookies) ? "missing" : expired ? "expired" : "configured";

    /// <summary>An account run succeeded: the cookies work.</summary>
    public void Ok() => expired = false;

    /// <summary>An account run failed; marks the account expired when yt-dlp blamed the sign-in.</summary>
    public bool Failed(string message)
    {
        if (!IsSignInError(message)) return false;
        if (!expired) Console.WriteLine("account: yt-dlp reported a sign-in problem with the cookies; refresh the cookies file");
        expired = true;
        return true;
    }

    /// <summary>yt-dlp's wording for refused or stale cookies ("Sign in to confirm...", "cookies are no longer valid", ...).</summary>
    internal static bool IsSignInError(string message)
    {
        var m = message.ToLowerInvariant();
        return m.Contains("sign in") || m.Contains("cookies") || m.Contains("login required") || m.Contains("log in")
            || m.Contains("not a bot") || m.Contains("account");
    }

    /// <summary>A temporary copy of the cookies file for one yt-dlp run (yt-dlp writes refreshed cookies back). Delete it after.</summary>
    public string Copy()
    {
        var path = Path.Combine(Path.GetTempPath(), "ytr-cookies-" + Guid.NewGuid().ToString("N") + ".txt");
        File.Copy(opts.Cookies!, path);
        return path;
    }
}
