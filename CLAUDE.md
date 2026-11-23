# CLAUDE.md

yt-resolver is a LAN sidecar: it resolves YouTube video ids to streams with yt-dlp and proxies them (audio, 360p progressive, 720p, 1080p and 2160p muxed by ffmpeg). Used by Terminal (ex Reel) and Tube (ex Station, ex Tunebox). See README.md for the API. Ported from Tube's (then Station's / Tunebox's) `Resolver`, `MediaClient` and `TtlCache`; keep their proven behaviour.

## Commands

- `dotnet build`, `dotnet test` (repo root).
- Run: `dotnet run --project src/YtResolver` (env `YTR_YTDLP`, `YTR_FFMPEG`, `YTR_PORT`, `YTR_TOKEN`, `YTR_COOKIES`, `YTR_ACCOUNT_TOKEN`).
- AOT check: `dotnet publish src/YtResolver -c Release -r win-x64 -o publish` (`publish/` is gitignored; `TreatWarningsAsErrors` fails the build on any trim or AOT warning).
- Docker: `docker build -f docker/Dockerfile -t yt-resolver:local .`; compose in `docker/compose.yaml`.
- Local tools (yt-dlp.exe etc.) go in the gitignored `.tools/`.

## Rules

- Native AOT: JSON output is source-generated (`ResolverJson` in `Models.cs`; add every new response type there). Parse yt-dlp output with `JsonDocument`, never reflection. No `Activator`, no dynamic loading.
- Pure logic (format selection, host check, expire parsing, search parsing, Range parsing) lives in `Formats.cs` and `MediaClient.ParseRange` so tests need no network or yt-dlp. Add a test for every change there.
- Keep: max 4 concurrent yt-dlp runs, 40 s timeout, cache until googlevideo `expire` minus 10 min (`Resolver.Ttl`), only `*.googlevideo.com` https hosts, TV-client exclusion default with plain-defaults retry after a refusal (`Resolver.Forget`), proxied chunks at most 4 MB, one re-resolve on 403/404/410.
- Config comes from `YTR_*` environment variables only (`Options.cs`). Document new ones in README.md and `docker/compose.yaml`.
- Account mode (`Account.cs`): cookies only for requests whose `X-Resolver-Account` equals `YTR_ACCOUNT_TOKEN` (constant-time) with `YTR_COOKIES` set; every `IResolver` call takes the account flag, and cache keys / `Forget` / the fallback set include it (`Resolver.Key`). yt-dlp gets `--cookies` with a per-run temp copy (`Account.Copy`), never the mounted file. A sign-in error on an account run sets `/info` `account: "expired"` and retries anonymously; success resets it. Never log cookie values. Unverified against live YouTube (no signed-in run was made when it was added).
- Never log the token. `/health` is the only route without the token check.
- Shell scripts keep LF endings (`.gitattributes`).

## YouTube notes (verified 2026-11-20)

- Format 18 (360p progressive mp4) is not offered when the TV clients are excluded; the Low variant adds the `mweb` client (`Resolver.Args`). The `android_vr` client offers it but its URLs answer 403.
- Tiers (`q`): `low` (format 18), `720` (default), `1080` (`bv*[vcodec^=avc1][height<=1080][ext=mp4]+ba[ext=m4a]`), `2160` (`bv*[vcodec^=vp09][height<=2160]+ba[ext=m4a]`, VP9 copied into fragmented mp4 with AAC). A muxed tier that fails falls back one tier at a time: 2160, 1080, 720, low (logged).
- 720p: `bv*[vcodec^=avc1][height<=720][ext=mp4]+ba[ext=m4a]` with `--print urls` gives the video URL then the audio URL; ffmpeg copies both into a fragmented mp4 on stdout (`Muxer`). If ffmpeg outputs nothing the route re-resolves once, then falls back to the low stream.
- `--flat-playlist` search results sometimes lack `channel`; the field is then an empty string.
