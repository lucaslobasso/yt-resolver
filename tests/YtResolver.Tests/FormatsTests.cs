namespace YtResolver.Tests;

public class FormatsTests
{
    [Theory]
    [InlineData("audio", null, Variant.Audio)]
    [InlineData("audio", "", Variant.Audio)]
    [InlineData("audio", "low", Variant.AudioLow)]
    [InlineData("video", null, Variant.Hd)]
    [InlineData("video", "720", Variant.Hd)]
    [InlineData("video", "1080", Variant.Hd1080)]
    [InlineData("video", "2160", Variant.Uhd)]
    [InlineData("video", "low", Variant.Low)]
    public void Select_maps_kind_and_quality(string kind, string? q, Variant expected) =>
        Assert.Equal(expected, Formats.Select(kind, q));

    [Theory]
    [InlineData("image", null)]
    [InlineData(null, null)]
    [InlineData("video", "1440")]
    [InlineData("video", "4k")]
    public void Select_rejects_unknown(string? kind, string? q) => Assert.Null(Formats.Select(kind, q));

    [Fact]
    public void Format_strings_match_the_contract()
    {
        Assert.StartsWith("bestaudio[ext=m4a]", Formats.Format(Variant.Audio));
        Assert.Equal("bestaudio[ext=m4a][abr<=64]/worstaudio[ext=m4a]/worstaudio", Formats.Format(Variant.AudioLow));
        Assert.StartsWith("18", Formats.Format(Variant.Low));
        Assert.Equal("bv*[vcodec^=avc1][height<=720][ext=mp4]+ba[ext=m4a]", Formats.Format(Variant.Hd));
        Assert.Equal("bv*[vcodec^=avc1][height<=1080][ext=mp4]+ba[ext=m4a]", Formats.Format(Variant.Hd1080));
        Assert.Equal("bv*[vcodec^=vp09][height<=2160]+ba[ext=m4a]", Formats.Format(Variant.Uhd));
    }

    [Fact]
    public void Fallback_chain_goes_2160_1080_720_low()
    {
        var chain = new List<Variant> { Variant.Uhd };
        while (Formats.Lower(chain[^1]) is { } next) chain.Add(next);
        Assert.Equal([Variant.Uhd, Variant.Hd1080, Variant.Hd, Variant.Low], chain);
        Assert.All(chain.Take(3), v => Assert.True(Formats.IsMuxed(v)));
        Assert.False(Formats.IsMuxed(Variant.Low));
        Assert.Null(Formats.Lower(Variant.Audio));
        Assert.Contains("urls", Resolver.Args("aqz-KE-bpKQ", Variant.Uhd, "", false));
    }

    [Fact]
    public void Args_use_music_host_for_audio_and_tv_exclusion_until_refused()
    {
        var a = Resolver.Args("aqz-KE-bpKQ", Variant.Audio, "default,-tv", false);
        Assert.Contains("youtube:player_client=default,-tv", a);
        Assert.EndsWith("music.youtube.com/watch?v=aqz-KE-bpKQ", a[^1]);
        Assert.EndsWith("music.youtube.com/watch?v=aqz-KE-bpKQ", Resolver.Args("aqz-KE-bpKQ", Variant.AudioLow, "default,-tv", false)[^1]);
        Assert.Equal("audio/mp4", Resolver.ToSource("https://r1.googlevideo.com/x?expire=1", "m4a", Variant.AudioLow).Mime);
        var plain = Resolver.Args("aqz-KE-bpKQ", Variant.Low, "default,-tv", true);
        Assert.DoesNotContain("--extractor-args", plain);
        Assert.Contains("youtube:player_client=default,-tv,mweb", Resolver.Args("aqz-KE-bpKQ", Variant.Low, "default,-tv", false));
        Assert.EndsWith("www.youtube.com/watch?v=aqz-KE-bpKQ", plain[^1]);
        Assert.Contains("urls", Resolver.Args("aqz-KE-bpKQ", Variant.Hd, "", false));
    }

    [Fact]
    public void ParseExpire_reads_the_unix_timestamp()
    {
        var uri = new Uri("https://rr1---sn-abc.googlevideo.com/videoplayback?expire=1790000000&id=x");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790000000), Formats.ParseExpire(uri));
    }

    [Theory]
    [InlineData("https://rr1.googlevideo.com/videoplayback")]
    [InlineData("https://RR1---SN-ABC.GoogleVideo.com/videoplayback?expire=abc")]
    public void ParseExpire_missing_or_bad_is_null_or_value(string url)
    {
        var e = Formats.ParseExpire(new Uri(url));
        Assert.Null(e);
    }

    [Theory]
    [InlineData("rr1---sn-abc.googlevideo.com", true)]
    [InlineData("RR1.GOOGLEVIDEO.COM", true)]
    [InlineData("googlevideo.com", false)]
    [InlineData("evil-googlevideo.com", false)]
    [InlineData("googlevideo.com.evil.com", false)]
    [InlineData("example.com", false)]
    public void Host_check(string host, bool ok) => Assert.Equal(ok, Formats.IsYouTubeMedia(host));

    [Fact]
    public void MediaUri_requires_https_and_googlevideo()
    {
        Assert.NotNull(Formats.MediaUri("https://rr1.googlevideo.com/x"));
        Assert.Null(Formats.MediaUri("http://rr1.googlevideo.com/x"));
        Assert.Null(Formats.MediaUri("https://example.com/x"));
        Assert.Null(Formats.MediaUri("not a url"));
    }

    [Theory]
    [InlineData("aqz-KE-bpKQ", true)]
    [InlineData("short", false)]
    [InlineData("aqz-KE-bpKQ1", false)]
    [InlineData("aqz KE-bpKQ", false)]
    [InlineData("../etc/pass", false)]
    public void Video_id(string id, bool ok) => Assert.Equal(ok, Formats.IsVideoId(id));

    [Fact]
    public void ParseSearch_reads_flat_playlist_entries()
    {
        const string json = """
        {"_type":"playlist","entries":[
          {"id":"aqz-KE-bpKQ","title":"Big Buck Bunny","channel":"Blender","uploader":"x","duration":635.0},
          {"id":"AAAAAAAAAAA","title":"No channel","uploader":"Up","duration":null},
          {"id":"bad","title":"skipped"},
          {"title":"no id"}
        ]}
        """;
        var r = Formats.ParseSearch(json);
        Assert.Equal(2, r.Length);
        Assert.Equal(new SearchItem("aqz-KE-bpKQ", "Big Buck Bunny", "Blender", 635), r[0]);
        Assert.Equal(new SearchItem("AAAAAAAAAAA", "No channel", "Up", 0), r[1]);
    }

    [Fact]
    public void ParseSearch_without_entries_is_empty() => Assert.Empty(Formats.ParseSearch("{}"));

    [Theory]
    [InlineData(null, null)]
    [InlineData("bytes=0-", 0L)]
    [InlineData("bytes=100-199", 100L)]
    public void Range_parses(string? header, long? start) => Assert.Equal(start, MediaClient.ParseRange(header)?.start);

    [Theory]
    [InlineData("bytes=5-2")]
    [InlineData("bytes=-500")]
    [InlineData("items=0-1")]
    public void Range_rejects_unsupported(string header) => Assert.Null(MediaClient.ParseRange(header));
}
