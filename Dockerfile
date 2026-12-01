FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble AS build
WORKDIR /src

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_GCHeapHardLimit=0x20000000

ARG TARGETARCH
ARG SBLN_CHANNEL=
ARG SBLN_VERSION=
ARG SBLN_COMMIT=

COPY sblngavnav6.csproj Directory.Build.props ./
COPY external/DTF/Directory.Build.props external/DTF/
COPY external/DTF/DTF.csproj external/DTF/
COPY TelegramExtensions/TelegramExtensions.csproj TelegramExtensions/
RUN --mount=type=cache,id=sbln-nuget,target=/root/.nuget/packages \
    rid=linux-$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64); \
    dotnet restore sblngavnav6.csproj -r "$rid" --disable-parallel

COPY . .
RUN --mount=type=cache,id=sbln-nuget,target=/root/.nuget/packages \
    rid=linux-$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64); \
    if [ -n "$SBLN_VERSION" ]; then set -- "-p:SblnVersion=$SBLN_VERSION"; else set --; fi; \
    dotnet publish sblngavnav6.csproj -c Release -o /app --no-restore -r "$rid" --self-contained false \
      -m:1 --disable-build-servers -p:UseSharedCompilation=false \
      -p:DebugType=none -p:DebugSymbols=false \
      "-p:SblnChannel=$SBLN_CHANNEL" "-p:SourceRevisionId=$SBLN_COMMIT" "$@"

FROM mcr.microsoft.com/dotnet/runtime:10.0.15-noble AS runtime
WORKDIR /app

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_GCHeapHardLimitPercent=75

RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates curl gnupg tzdata \
        libfontconfig1 fontconfig fonts-liberation fonts-dejavu-core fonts-noto-color-emoji ffmpeg tesseract-ocr tesseract-ocr-rus tesseract-ocr-eng \
    && install -m 0755 -d /etc/apt/keyrings \
    && curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc \
    && chmod a+r /etc/apt/keyrings/docker.asc \
    && echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu noble stable" > /etc/apt/sources.list.d/docker.list \
    && curl -fsSL https://packages.microsoft.com/config/ubuntu/24.04/packages-microsoft-prod.deb -o /tmp/packages-microsoft-prod.deb \
    && dpkg -i /tmp/packages-microsoft-prod.deb \
    && rm /tmp/packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y --no-install-recommends docker-ce-cli libmsquic \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app ./

ARG SBLN_CHANNEL=
ARG SBLN_VERSION=
ARG SBLN_COMMIT=
LABEL sbln.version="$SBLN_VERSION" sbln.channel="$SBLN_CHANNEL" sbln.commit="$SBLN_COMMIT"
HEALTHCHECK --interval=10s --timeout=3s --start-period=120s --retries=6 CMD test -f /tmp/sbln-ready || exit 1

ENTRYPOINT ["sh", "-eu", "-c", "rm -f /tmp/sbln-ready; mkdir -p /opt/sbln/data /opt/sbln/logs \"${SBLN_AUDIO_DIR:-/opt/sbln/audio/stable}\"; exec dotnet /app/sblngavnav6.dll \"$@\"", "sbln"]
