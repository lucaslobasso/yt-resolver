using System.Text.Json.Serialization;

namespace YtResolver;

public sealed record InfoResponse(string Name, string Version, string? Ytdlp);

public sealed record ResolveResponse(string Url, string Ext, DateTimeOffset ExpiresAt);

public sealed record SearchItem(string Id, string Title, string Channel, int DurationSec);

public sealed record ErrorResponse(string Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InfoResponse))]
[JsonSerializable(typeof(ResolveResponse))]
[JsonSerializable(typeof(SearchItem[]))]
[JsonSerializable(typeof(ErrorResponse))]
public partial class ResolverJson : JsonSerializerContext;
