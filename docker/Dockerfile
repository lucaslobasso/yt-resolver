# yt-resolver: AOT service + yt-dlp (Python venv) + Deno + ffmpeg.
# Build from the repo root:  docker build -f docker/Dockerfile -t yt-resolver .
# Multi-arch: works for linux/amd64 and linux/arm64 (buildx sets TARGETARCH).

# ---- service (Native AOT) --------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS server
ARG TARGETARCH
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY nuget.config YtResolver.slnx ./
COPY src/ src/
RUN case "${TARGETARCH:-amd64}" in arm64) RID=linux-arm64 ;; *) RID=linux-x64 ;; esac \
 && dotnet publish src/YtResolver -c Release -r "$RID" -o /out --nologo \
 && rm -f /out/*.pdb /out/*.dbg /out/*.staticwebassets.*.json

# ---- deno (JavaScript runtime yt-dlp uses for YouTube's player challenges) -------------------
FROM debian:bookworm-slim AS deno
ARG TARGETARCH
ARG DENO_VERSION=2.9.7
RUN apt-get update && apt-get install -y --no-install-recommends unzip ca-certificates curl && rm -rf /var/lib/apt/lists/* \
 && case "${TARGETARCH:-amd64}" in arm64) DA=aarch64 ;; *) DA=x86_64 ;; esac \
 && curl -fsSL -o /tmp/deno.zip "https://github.com/denoland/deno/releases/download/v${DENO_VERSION}/deno-${DA}-unknown-linux-gnu.zip" \
 && unzip /tmp/deno.zip -d /out && chmod +x /out/deno

# ---- runtime ---------------------------------------------------------------------------------
# Python slim (Debian bookworm): yt-dlp runs as a Python package (no per-call unpacking like the
# standalone build), and the image already has the OpenSSL and CA certificates the service needs.
FROM python:3.13-slim-bookworm
LABEL org.opencontainers.image.source="https://github.com/lucaslobasso/yt-resolver"
LABEL org.opencontainers.image.description="yt-resolver: YouTube resolve and stream sidecar (yt-dlp + ffmpeg) for Terminal and Tube"
LABEL org.opencontainers.image.licenses="MIT"
ARG YTDLP_VERSION=2026.10.26
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg ca-certificates curl && rm -rf /var/lib/apt/lists/* \
 && useradd --create-home --uid 1000 ytr \
 && python -m venv /opt/ytdlp \
 && /opt/ytdlp/bin/pip install --no-cache-dir "yt-dlp[default]==${YTDLP_VERSION}" \
 && chown -R ytr:ytr /opt/ytdlp
COPY --from=deno /out/deno /usr/local/bin/deno
COPY --from=server /out/yt-resolver /app/yt-resolver
COPY docker/entrypoint.sh /app/entrypoint.sh
RUN chmod +x /app/entrypoint.sh /app/yt-resolver

ENV YTR_PORT=7340 \
    YTR_YTDLP=/opt/ytdlp/bin/yt-dlp \
    YTR_FFMPEG=ffmpeg \
    YTR_UPDATE_YTDLP=1 \
    PATH=/opt/ytdlp/bin:$PATH
USER ytr
EXPOSE 7340
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD curl -fsS "http://localhost:${YTR_PORT}/health" || exit 1
ENTRYPOINT ["/app/entrypoint.sh"]
