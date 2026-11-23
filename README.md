# yt-resolver

A small LAN service that turns YouTube video ids into playable streams with [yt-dlp](https://github.com/yt-dlp/yt-dlp), and proxies them. One instance serves several apps: the [Terminal](https://github.com/lucaslobasso/terminal) media player (trailers and recaps on Samsung Tizen TVs) and the [Tube](https://github.com/lucaslobasso/station) music player (formerly Station).

> Unofficial. yt-resolver uses yt-dlp, is for personal use, is not affiliated with Google or YouTube, and can break when YouTube changes things (updating yt-dlp usually fixes it).

## How it fits together

```
 Terminal (TV / web) ─┐
 Tube ────────────────┼──>  yt-resolver  ──>  yt-dlp ──> stream URLs (googlevideo)
 any HTTP client ─────┘     (port 7340)  ──>  ffmpeg (720p mux)
```

The apps never talk to YouTube. The service asks yt-dlp for the stream URL, caches it until 10 minutes before it expires, and streams the bytes itself: no CORS trouble on the TV, Range requests for seeking always work, and an expired URL is renewed transparently.

## API

All responses are JSON (camelCase) unless noted. Ids are 11-character YouTube video ids (`^[A-Za-z0-9_-]{11}$`).

| Route | Answer |
|---|---|
| `GET /health` | `200 ok` (plain text, never needs the token) |
| `GET /info` | `{ name, version, ytdlp, account }` (`ytdlp` is the yt-dlp version, or `null` when it cannot be started; `account` is `missing`, `configured` or `expired`, see Account mode) |
| `GET /resolve/{id}?kind=audio\|video` | `{ url, ext, expiresAt }`. Audio is m4a (AAC) when available; `kind=audio&q=low` gives the low-bitrate variant (itag 139, about 48 kbps AAC, falling back to the lowest audio). Video is the single-URL 360p mp4 (format 18), also with `q=low`. |
| `GET /search?q=&limit=N` | `[{ id, title, channel, durationSec }]`. `limit` 1 to 20, default 5. Cached for 1 hour. |
| `GET\|HEAD /stream/{id}?kind=audio` | Audio, with Range support (answers 206). |
| `GET\|HEAD /stream/{id}?kind=audio&q=low` | Low-bitrate audio (about 48 kbps AAC), same Range support. Cached separately from the default. |
| `GET\|HEAD /stream/{id}?kind=video&q=low` | Progressive mp4 (360p, avc1 + aac), with Range support. |
| `GET\|HEAD /stream/{id}?kind=video&q=1080` | 1080p avc1 + m4a, muxed like 720. Falls back to 720, then low. |
| `GET\|HEAD /stream/{id}?kind=video&q=2160` | Up to 2160p VP9 (copied, no transcode) + m4a AAC in a fragmented mp4, muxed like 720. Needs a TV or browser with VP9 in MP4 support. Falls back to 1080, 720, then low. |
| `GET\|HEAD /stream/{id}?kind=video&q=720` | Default for video. 720p avc1 + m4a muxed live by ffmpeg into a fragmented mp4: status 200, no `Content-Length`, no Range (a Range header is ignored). `HEAD` answers 200 with `Content-Type: video/mp4` only. If 720p cannot be resolved, it serves the low stream instead. Valid `q` for video: `low`, `720`, `1080`, `2160`. |

Errors: `400` bad id or parameter, `401` token missing or wrong, `502` YouTube or yt-dlp failed. Body `{ "error": "..." }`.

Behaviour worth knowing:

- Stream requests are proxied in chunks of at most 4 MB; an open-ended `bytes=N-` gets 4 MB and the player asks for the rest.
- A 403, 404 or 410 from the media host triggers one re-resolve (using yt-dlp's plain client defaults).
- At most 4 yt-dlp runs at once, each with a 40 second timeout. Only `https://*.googlevideo.com` URLs are accepted from yt-dlp.
- Closing the connection during a 720p stream kills ffmpeg.

## Run

### Docker (recommended)

The image carries yt-dlp (updated on every start), Deno (which yt-dlp uses for YouTube's player checks) and ffmpeg. It runs as a non-root user, has a health check on `/health`, and builds for `linux/amd64` and `linux/arm64`.

```
docker compose -f docker/compose.yaml up -d --build
```

```yaml
services:
  yt-resolver:
    build: { context: .., dockerfile: docker/Dockerfile }
    restart: unless-stopped
    ports: ["7340:7340"]
    environment:
      YTR_UPDATE_YTDLP: "1"
      # YTR_TOKEN: change-me
```

When playback breaks after a YouTube change, `docker restart yt-resolver` updates yt-dlp.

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
| `YTR_FFMPEG` | `ffmpeg` | ffmpeg command or path (720p only). |
| `YTR_YTDLP_CLIENTS` | `default,-tv_samsung,-tv,-tv_simply` | yt-dlp's YouTube clients (`player_client`); `none` lets yt-dlp choose. The TV clients are left out because their URLs have been refused to anything but yt-dlp's own downloader. |
| `YTR_TOKEN` | (none) | When set, every route except `/health` needs the header `X-Resolver-Token: <value>`. |
| `YTR_COOKIES` | (none) | Path to a Netscape `cookies.txt` of a YouTube (Music) account. Only used for account requests (below). Mount it read-only. |
| `YTR_ACCOUNT_TOKEN` | (none) | Secret that turns a request into an account request: header `X-Resolver-Account: <value>`. Both this and `YTR_COOKIES` must be set. |
| `YTR_UPDATE_YTDLP` | `1` in Docker | `1` updates yt-dlp when the container starts; `0` keeps the version in the image. |

## Account mode

Optional, for apps with a signed-in user (Tube): Premium audio quality and age-restricted videos.

- A request (`/resolve`, `/stream`, `/search`) uses the account only when it carries `X-Resolver-Account` equal to `YTR_ACCOUNT_TOKEN` (constant-time compare) and `YTR_COOKIES` is set. Every other request is anonymous, exactly as without an account (Terminal never sends the header).
- yt-dlp gets `--cookies <copy>`: a temporary copy of the file per run, deleted afterwards, because yt-dlp writes refreshed cookies back. The configured file is only read (mount it `:ro`). Cookie values are never logged.
- Account and anonymous URLs are cached apart (cache keys and the refused-once set include the account flag).
- When yt-dlp reports a sign-in or cookie error on an account request, `/info` says `account: "expired"` and the request is retried anonymously; the next successful account run resets it. Refresh the cookies file to fix it; no restart needed (each run copies the current file).

## How apps use it

- **Tube** (formerly Station): set its resolver address (`TUBE_RESOLVER_URL`) to `http://<host>:7340` and play `/stream/{id}?kind=audio` in an `<audio>` element. Signed in, it also sends `X-Resolver-Account` (`TUBE_RESOLVER_ACCOUNT_TOKEN` = `YTR_ACCOUNT_TOKEN`). Calling `/resolve/{id}?kind=audio` ahead of time warms the cache for instant starts.
- **Terminal**: search a trailer with `/search?q=<title> trailer`, then play `/stream/{id}?kind=video` in a `<video>` element (720p; use `q=low` on TVs that struggle, where seeking also works).
- Any client behind a token sends `X-Resolver-Token` on every request.

## Troubleshooting

| Problem | Fix |
|---|---|
| `/info` shows `"ytdlp": null` | Install yt-dlp or set `YTR_YTDLP`. |
| `/info` shows `"account": "expired"` | The cookies were refused. Export `cookies.txt` again from a private window signed in to YouTube Music and replace the file. |
| Streams stopped working after working before | Update yt-dlp (`docker restart yt-resolver`, or `winget upgrade yt-dlp.yt-dlp`). |
| 720p always plays the low stream | ffmpeg is missing or failing; check the log and `YTR_FFMPEG`. |
| The first request takes a few seconds | Normal: yt-dlp resolves it. Later ones come from the cache. |

## Development

```
dotnet build
dotnet test
dotnet publish src/YtResolver -c Release -r win-x64     # Native AOT
```

## Layout

- `src/YtResolver/`: .NET 11 Native AOT minimal API. `Resolver.cs` (yt-dlp), `MediaClient.cs` (Range proxy), `Muxer.cs` (ffmpeg mux, 720/1080/2160), `Formats.cs` (pure logic), `TtlCache.cs`, `Options.cs`, `Models.cs`, `Program.cs`.
- `tests/YtResolver.Tests/`: xunit tests for the pure logic.
- `docker/`: `Dockerfile`, `entrypoint.sh`, `compose.yaml`.

MIT licensed.
