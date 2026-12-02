# CLAUDE.md

yt-resolver is a LAN sidecar: it resolves YouTube video ids to streams with yt-dlp and proxies them (audio, 360p progressive, 720p, 1080p and 2160p muxed by ffmpeg). Used by Terminal (ex Reel) and Tube (ex Station, ex Tunebox). See README.md for the API. Ported from Tube's (then Station's / Tunebox's) `Resolver`, `MediaClient` and `TtlCache`; keep their proven behaviour.

## Commands

- `dotnet build`, `dotnet test` (repo root).
- Run: `dotnet run --project src/YtResolver` (env `YTR_YTDLP`, `YTR_FFMPEG`, `YTR_PORT`, `YTR_TOKEN`).
- AOT check: `dotnet publish src/YtResolver -c Release -r win-x64 -o publish` (`publish/` is gitignored; `TreatWarningsAsErrors` fails the build on any trim or AOT warning).
- Docker: `docker build -f docker/Dockerfile -t yt-resolver:local .`; compose in `docker/compose.yaml`.
- Local tools (yt-dlp.exe etc.) go in the gitignored `.tools/`.

## Rules

- Native AOT: JSON output is source-generated (`ResolverJson` in `Models.cs`; add every new response type there). Parse yt-dlp output with `JsonDocument`, never reflection. No `Activator`, no dynamic loading.
- Pure logic (format selection, host check, expire parsing, search parsing, Range parsing) lives in `Formats.cs` and `MediaClient.ParseRange` so tests need no network or yt-dlp. Add a test for every change there.
- Keep: muxed tiers built as complete faststart MP4 files (never a live fragmented pipe: Tizen 5.0's player shows one frame and stalls on it), H.264 + AAC for 720/1080, AAC required on every tier; max 4 concurrent yt-dlp runs, 40 s timeout, cache until googlevideo `expire` minus 10 min (`Resolver.Ttl`), only `*.googlevideo.com` https hosts, TV-client exclusion default with plain-defaults retry after a refusal (`Resolver.Forget`), proxied chunks at most 4 MB, one re-resolve on 403/404/410.
- Config comes from `YTR_*` environment variables only (`Options.cs`). Document new ones in README.md and `docker/compose.yaml`.
- Account mode was removed 2026-11-29: Tube moved to Google OAuth and the YouTube Data API, so audio is anonymous. Setting the old account variables only logs one startup line; do not bring it back.
- Never log the token. `/health` is the only route without the token check.
- Shell scripts keep LF endings (`.gitattributes`).

## YouTube notes (verified 2026-11-20)

- Format 18 (360p progressive mp4) is not offered when the TV clients are excluded; the Low variant adds the `mweb` client (`Resolver.Args`). The `android_vr` client offers it but its URLs answer 403.
- Tiers (`q`): `low` (format 18), `720` (default), `1080` (`bv*[vcodec^=avc1][height<=1080][ext=mp4][protocol=https]+ba[ext=m4a][protocol=https]`), `2160` (`bv*[vcodec~='^vp0?9'][height<=2160][protocol=https]+...`, VP9 copied into mp4 with AAC; https VP9 is named `vp9`, HLS VP9 `vp09.*`, and without `[protocol=https]` the HLS one won, checked 2026-12-02). A muxed tier that fails falls back one tier at a time: 2160, 1080, 720, low (logged).
- Muxed tiers: `--print urls --print vcodec --print acodec` gives the video URL, the audio URL and both codecs (`Resolver.ParsePair`, checked by `Formats.PairProblem`). `MuxCache` downloads both in parallel 4 MB ranges (a plain GET is throttled to about 0.6 MB/s; ranges give 5 to 10 MB/s each), ffmpeg copies them into `<id>.<tier>.mp4` with `+faststart`, and the route serves it with `PhysicalFile` (Range). A 403/404/410 during the download re-resolves once; any other failure falls back one tier. `422` when even format 18 is unavailable.
- `--flat-playlist` search results sometimes lack `channel`; the field is then an empty string.
