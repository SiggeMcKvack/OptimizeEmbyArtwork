# Builds the plugin DLL with static mozjpeg (cjpeg) and oxipng binaries embedded for linux x64 and arm64.
# Usage: docker build --output dist .

ARG MOZJPEG_VERSION=v4.1.5
ARG MOZJPEG_COMMIT=6c9f0897afa1c2738d7222a0a9ab49e8b536a267
ARG OXIPNG_VERSION=10.2.1

# Static cjpeg, compiled separately for each architecture (no cross-compiling; the foreign one runs emulated).
FROM --platform=linux/amd64 alpine:3.22 AS mozjpeg-x64
ARG MOZJPEG_VERSION
ARG MOZJPEG_COMMIT
COPY build/mozjpeg.sh /
RUN sh /mozjpeg.sh ${MOZJPEG_VERSION} ${MOZJPEG_COMMIT}

FROM --platform=linux/arm64 alpine:3.22 AS mozjpeg-arm64
ARG MOZJPEG_VERSION
ARG MOZJPEG_COMMIT
COPY build/mozjpeg.sh /
RUN sh /mozjpeg.sh ${MOZJPEG_VERSION} ${MOZJPEG_COMMIT}

FROM alpine:3.22 AS oxipng
ARG OXIPNG_VERSION
WORKDIR /out
RUN set -e; \
    fetch() { wget -qO o.tgz "https://github.com/oxipng/oxipng/releases/download/v${OXIPNG_VERSION}/oxipng-${OXIPNG_VERSION}-$1-unknown-linux-musl.tar.gz"; \
      echo "$2  o.tgz" | sha256sum -c -; mkdir -p "$3"; tar -xzf o.tgz --strip-components=1 -C "$3" "oxipng-${OXIPNG_VERSION}-$1-unknown-linux-musl/oxipng"; rm o.tgz; }; \
    fetch x86_64 1813750ef592c5350ca79c88f98b2c0876d05c826dc7156245256d4255c1ad17 linux-x64; \
    fetch aarch64 ff21aa2a005b324c8dfbdf13cd2f469fb6728b27dacded82635824ecd12e3b35 linux-arm64

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/ArtworkOptimizer/ArtworkOptimizer.csproj ArtworkOptimizer/
RUN dotnet restore ArtworkOptimizer/ArtworkOptimizer.csproj
COPY --from=oxipng /out/ ArtworkOptimizer/native/
COPY --from=mozjpeg-x64 /build/cjpeg-static ArtworkOptimizer/native/linux-x64/cjpeg
COPY --from=mozjpeg-arm64 /build/cjpeg-static ArtworkOptimizer/native/linux-arm64/cjpeg
COPY src/ArtworkOptimizer/ ArtworkOptimizer/
RUN dotnet build ArtworkOptimizer/ArtworkOptimizer.csproj -c Release --no-restore -o /out

FROM scratch
COPY --from=build /out/ArtworkOptimizer.dll /
