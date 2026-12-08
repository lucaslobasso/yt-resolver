# yt-resolver

A small LAN service that turns YouTube video ids into playable streams with [yt-dlp](https://github.com/yt-dlp/yt-dlp), and proxies them. One instance serves several apps: the [Terminal](https://github.com/lucaslobasso/terminal) media player (trailers and recaps on Samsung Tizen TVs) and the [Tube](https://github.com/lucaslobasso/tube) music player (formerly Station).

> Unofficial. yt-resolver uses yt-dlp, is for personal use, is not affiliated with Google or YouTube, and can break when YouTube changes things (updating yt-dlp usually fixes it).

## How it fits together

```
 Terminal (TV / web) ─┐
 Tube ────────────────┼──>  yt-resolver  ──>  yt-dlp ──> stream URLs (googlevideo)
 any HTTP client ─────┘     (port 7340)  ──>  ffmpeg (720p/1080p/2160p mux into cached files)
```

The apps never talk to YouTube. The service asks yt-dlp for the stream URL, caches it until 10 minutes before it expires, and streams the bytes itself: no CORS trouble on the TV, Range requests for seeking always work, and an expired URL is renewed transparently.

## API

All responses are JSON (camelCase) unless noted. Ids are 11-character YouTube video ids (`^[A-Za-z0-9_-]{11}$`).

| Route | Answer |
|---|---|
| `GET /health` | `200 ok` (plain text, never needs the token) |
| `GET /info` | `{ name, version, ytdlp }` (`ytdlp` is the yt-dlp version, or `null` when it cannot be started) |
| `GET /resolve/{id}?kind=audio\|video` | `{ url, ext, expiresAt }`. Audio is m4a (AAC) when available; `kind=audio&q=low` gives the low-bitrate variant (itag 139, about 48 kbps AAC, falling back to the lowest audio). Video is the single-URL 360p mp4 (format 18), also with `q=low`. |
| `GET /search?q=&limit=N` | `[{ id, title, channel, durationSec }]`. `limit` 1 to 20, default 5. Cached for 1 hour. |
| `GET\|HEAD /stream/{id}?kind=audio` | Audio, with Range support (answers 206). |
| `GET\|HEAD /stream/{id}?kind=audio&q=low` | Low-bitrate audio (about 48 kbps AAC), same Range support. Cached separately from the default. |
| `GET\|HEAD /stream/{id}?kind=video&q=low` | Progressive mp4 (360p, avc1 + aac), with Range support. |
| `GET\|HEAD /stream/{id}?kind=video&q=720` | Default for video. Up to 720p H.264 (avc1) + AAC (m4a). The two DASH files are downloaded (parallel 4 MB ranges) and copied by ffmpeg into one complete mp4 with the `moov` box first (faststart), cached on disk, then served as a file: `Content-Length`, Range (206), a real duration. The first request waits for the build (a 2 minute 1080p trailer: about 3 s; an 11 minute 1080p60 recap: about 12 to 18 s); later ones are instant. Valid `q` for video: `low`, `720`, `1080`, `2160`. |
| `GET\|HEAD /stream/{id}?kind=video&q=1080` | 1080p H.264 + AAC, built like 720. Falls back to 720, then low. |
| `GET\|HEAD /stream/{id}?kind=video&q=2160` | Up to 2160p VP9 (copied, no transcode) + AAC, built like 720. Needs a TV or browser with VP9 in MP4 support (not Tizen 5.0). Falls back to 1080, 720, then low. |

Errors: `400` bad id or parameter, `401` token missing or wrong, `422` (video only) no tier has H.264 video with AAC audio, `502` YouTube or yt-dlp failed. Body `{ "error": "..." }`.

Behaviour worth knowing:

- Stream requests are proxied in chunks of at most 4 MB; an open-ended `bytes=N-` gets 4 MB and the player asks for the rest.
- A 403, 404 or 410 from the media host triggers one re-resolve (using yt-dlp's plain client defaults).
- At most 4 yt-dlp runs at once, each with a 40 second timeout. Only `https://*.googlevideo.com` URLs are accepted from yt-dlp.
- Every muxed tier needs H.264 video (2160: VP9) and AAC audio, both over plain https (no HLS); the codecs yt-dlp reports are checked before anything is downloaded, and ffmpeg maps the audio as required, so a muxed file never lacks sound. A tier that does not qualify falls back one tier (logged).
- Concurrent requests for the same video and tier share one build. Built files live in `YTR_CACHE_DIR` up to `YTR_CACHE_MB` (least recently used out first); leaving the player does not cancel a build.

## Try it

With the container running (add `-H "X-Resolver-Token: <token>"` if you set `YTR_TOKEN`):

```
$ curl http://localhost:7340/info
{"name":"yt-resolver","version":"0.4.0","ytdlp":"2026.12.06"}

$ curl "http://localhost:7340/search?q=nujabes+luv+sic&limit=2"
[{"id":"Y4HWvsGs0rY","title":"Nujabes - Luv(sic) feat.Shing02 [Official Audio]","channel":"Nujabes","durationSec":281},
 {"id":"Fwv2gnCFDOc","title":"Nujabes - Luv(sic.) pt3 (feat. Shing02) [Official Audio]","channel":"Nujabes","durationSec":337}]

$ curl -r 0-99 -o /dev/null -w "%{http_code} %{content_type}
" "http://localhost:7340/stream/Y4HWvsGs0rY?kind=audio"
206 audio/mp4
```

(Run it from the same machine, or replace `localhost` with the server's address. In the Docker compose file the port is published; remove the `ports` entry if only other containers should reach it.)

## Run

### Docker (recommended)

A prebuilt image is published to the GitHub Container Registry as `ghcr.io/lucaslobasso/yt-resolver` (`latest` follows `main`, version tags follow releases; linux/amd64). It carries yt-dlp (updated on every start), Deno (which yt-dlp uses for YouTube's player checks) and ffmpeg, runs as a non-root user and has a health check on `/health`.

```
docker run -d --name yt-resolver --restart unless-stopped -p 7340:7340 ghcr.io/lucaslobasso/yt-resolver:latest
```

Or with Compose:

```yaml
services:
  yt-resolver:
    image: ghcr.io/lucaslobasso/yt-resolver:latest
    container_name: yt-resolver
    restart: unless-stopped
    ports: ["7340:7340"]
    environment:
      YTR_UPDATE_YTDLP: "1"
      # YTR_TOKEN: change-me
```

When playback breaks after a YouTube change, `docker restart yt-resolver` updates yt-dlp. For a new image: `docker compose pull && docker compose up -d`.

**Build the image yourself** (any architecture, `linux/amd64` and `linux/arm64` both work), from a clone of this repo:

```
docker compose -f docker/compose.yaml up -d --build
```

### From source

Needs the .NET 11 SDK, [yt-dlp](https://github.com/yt-dlp/yt-dlp) (`winget install yt-dlp.yt-dlp`) and, for 720p, ffmpeg.

```
dotnet run --project src/YtResolver
```

## Settings

Environment variables:

| Variable | Default | What it does |
|---|---|---|
| `YTR_PORT` | `7340` | Port to listen on (all interfaces). |
| `YTR_YTDLP` | `yt-dlp` | yt-dlp command or path. |
| `YTR_FFMPEG` | `ffmpeg` | ffmpeg command or path (720p, 1080p, 2160p). |
| `YTR_CACHE_DIR` | temp dir + `/yt-resolver` | Where muxed videos are built and cached. |
| `YTR_CACHE_MB` | `2048` | Size limit of that cache (100 or more). |
| `YTR_YTDLP_CLIENTS` | `default,-tv_samsung,-tv,-tv_simply` | yt-dlp's YouTube clients (`player_client`); `none` lets yt-dlp choose. The TV clients are left out because their URLs have been refused to anything but yt-dlp's own downloader. |
| `YTR_TOKEN` | (none) | When set, every route except `/health` needs the header `X-Resolver-Token: <value>`. |
| `YTR_UPDATE_YTDLP` | `1` in Docker | `1` updates yt-dlp when the container starts; `0` keeps the version in the image. |

## How apps use it

- **Tube** (formerly Station): set its resolver address (`TUBE_RESOLVER_URL`) to `http://<host>:7340` and play `/stream/{id}?kind=audio` in an `<audio>` element. Audio is always anonymous. Calling `/resolve/{id}?kind=audio` ahead of time warms the cache for instant starts.
- **Terminal**: search a trailer with `/search?q=<title> trailer`, then play `/stream/{id}?kind=video` in a `<video>` element (720p by default, `q=1080` on Tizen; every video tier supports Range and seeking).
- Any client behind a token sends `X-Resolver-Token` on every request.

## Troubleshooting

| Problem | Fix |
|---|---|
| `/info` shows `"ytdlp": null` | Install yt-dlp or set `YTR_YTDLP`. |
| Streams stopped working after working before | Update yt-dlp (`docker restart yt-resolver`, or `winget upgrade yt-dlp.yt-dlp`). |
| 720p always plays the low stream | ffmpeg is missing or failing; check the log and `YTR_FFMPEG`. |
| A video takes a while to start the first time | Normal: the muxed tiers are downloaded and built in full before the first byte (the log prints `built 1080p for <id>: N MB in T s`). |
| The first request takes a few seconds | Normal: yt-dlp resolves it. Later ones come from the cache. |

## Development

```
dotnet build
dotnet test
dotnet publish src/YtResolver -c Release -r win-x64     # Native AOT
```

## Layout

- `src/YtResolver/`: .NET 11 Native AOT minimal API. `Resolver.cs` (yt-dlp), `MediaClient.cs` (Range proxy), `MuxCache.cs` (ranged download + ffmpeg mux into cached files, 720/1080/2160), `Formats.cs` (pure logic), `TtlCache.cs`, `Options.cs`, `Models.cs`, `Program.cs`.
- `tests/YtResolver.Tests/`: xunit tests for the pure logic.
- `docker/`: `Dockerfile`, `entrypoint.sh`, `compose.yaml`.

MIT licensed.
