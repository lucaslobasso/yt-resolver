using System.Text.Json.Serialization;

namespace YtResolver;

/// <summary>Account: "missing" (not configured or no cookies file), "configured", or "expired" (yt-dlp reported a sign-in error on an account request).</summary>
public sealed record InfoResponse(string Name, string Version, string? Ytdlp, string Account = "missing");

public sealed record ResolveResponse(string Url, string Ext, DateTimeOffset ExpiresAt);

public sealed record SearchItem(string Id, string Title, string Channel, int DurationSec);

public sealed record ErrorResponse(string Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InfoResponse))]
[JsonSerializable(typeof(ResolveResponse))]
[JsonSerializable(typeof(SearchItem[]))]
[JsonSerializable(typeof(ErrorResponse))]
public partial class ResolverJson : JsonSerializerContext;
