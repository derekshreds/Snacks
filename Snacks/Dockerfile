# check=skip=SecretsUsedInArgOrEnv
# The parser directive above must stay the file's first line. BuildKit's SecretsUsedInArgOrEnv lint flags any ARG whose
# name holds "KEY"; the one it would flag here, JELLYFIN_KEY_FINGERPRINT, is the public fingerprint of Jellyfin's signing
# key, not a secret. This file takes no secret as an ARG or ENV.
# Use the official ASP.NET Core runtime as base image (Ubuntu Noble 24.04)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
# The image is published for linux/amd64 and linux/arm64 (build-and-export.sh / .bat). TARGETARCH (set by BuildKit for the
# target platform; amd64 when unset, as with the legacy builder) selects the architecture-specific lines below; every one
# renders exactly as before for amd64. No default here: a declared default would win over BuildKit's value.
ARG TARGETARCH
WORKDIR /app
EXPOSE 6767

# Add Jellyfin repo for jellyfin-ffmpeg (custom FFmpeg with full VAAPI/QSV support). Its signing key is trusted only when
# it is exactly one primary key with the pinned fingerprint (Jellyfin Team <team@jellyfin.org>), so a swapped key fails
# the build instead of signing the ffmpeg every image ships. The same pin is in .github/workflows/ci.yml
# (JELLYFIN_KEY_FINGERPRINT of the "Install FFmpeg" step): change both together, like the jellyfin-ffmpeg7 version pin below.
ARG JELLYFIN_KEY_FINGERPRINT=4918AABC486CA052358D778D49023CD01DE21A7B
RUN apt-get update && apt-get install -y curl gnupg && \
    mkdir -p /etc/apt/keyrings && \
    key="$(mktemp)" && \
    curl -fsSL https://repo.jellyfin.org/jellyfin_team.gpg.key -o "$key" && \
    primaries="$(gpg --show-keys --with-colons "$key" | awk -F: '$1 == "pub" { n++ } END { print n + 0 }')" && \
    fingerprint="$(gpg --show-keys --with-colons "$key" | awk -F: '$1 == "fpr" && !seen { print $10; seen = 1 }')" && \
    if [ "$primaries" != 1 ] || [ "$fingerprint" != "$JELLYFIN_KEY_FINGERPRINT" ]; then \
        echo "The Jellyfin signing key is not the pinned one (got ${fingerprint:-none}, ${primaries} primary keys)" >&2; \
        exit 1; \
    fi && \
    gpg --batch --yes --dearmor -o /etc/apt/keyrings/jellyfin.gpg "$key" && \
    rm -f "$key" && \
    printf "Types: deb\nURIs: https://repo.jellyfin.org/ubuntu\nSuites: noble\nComponents: main\nArchitectures: ${TARGETARCH:-amd64}\nSigned-By: /etc/apt/keyrings/jellyfin.gpg\n" \
    > /etc/apt/sources.list.d/jellyfin.sources

# Install jellyfin-ffmpeg7, Intel VAAPI drivers, supporting libraries, and the runtime
# deps that SkiaSharp needs for its native bitmap decoder (libfontconfig1, libfreetype6).
# jellyfin-ffmpeg7 7.1.4-1 is the floor: it carries Jellyfin's backport of the MagicYUV
# decoder fix (PixelSmash, CVE-2026-8461), which matters because Snacks probes every file
# it scans. Stay on the 7.1 line — jellyfin-ffmpeg8 is a different FFmpeg major version.
# THREE PINS MOVE TOGETHER: this one (JELLYFIN_FFMPEG_VERSION), .github/workflows/ci.yml's, and the
# Linux desktop app's (electron-app/scripts/fetch-ffmpeg-linux.sh JELLYFIN_FFMPEG_VERSION, with its
# SHA-256 values). It is also part of the image description below: a server release built for another
# pin asks for a new image instead of updating in place.
# The TesseractOCR NuGet only ships native libs for Windows; on Linux its LibraryLoader
# dlopens the system libtesseract.so.5 / libleptonica.so.6, so libtesseract5 +
# libleptonica must be present. The Intel VAAPI drivers exist for amd64 only.
ARG JELLYFIN_FFMPEG_VERSION=7.1.4-3
RUN apt-get update && apt-get install -y \
    coreutils \
    gosu \
    jellyfin-ffmpeg7=${JELLYFIN_FFMPEG_VERSION}* \
    $([ "${TARGETARCH:-amd64}" = amd64 ] && echo intel-media-va-driver-non-free i965-va-driver) \
    mesa-va-drivers \
    va-driver-all \
    vainfo \
    libva-drm2 \
    libfontconfig1 \
    libfreetype6 \
    libtesseract5 \
    && rm -rf /var/lib/apt/lists/*

# Pre-create the snacks user so PUID/PGID can re-target it at startup. We
# don't switch USER here — the entrypoint decides at runtime based on PUID:
# when set, it drops privileges with gosu; when unset, it stays root to
# preserve back-compat with deployments that need direct /dev/dri access.
#
# Ubuntu Noble's base image ships an "ubuntu" user at UID 1000 — drop it
# first so our useradd -u 1000 doesn't collide. The entrypoint can still
# remap to any PUID/PGID at runtime.
RUN userdel -r ubuntu 2>/dev/null || true && \
    useradd -m -u 1000 -s /bin/bash snacks && \
    (usermod -aG video snacks  || true) && \
    (usermod -aG render snacks || true)

# TesseractOCR's LibraryLoader hardcodes Windows-DLL filenames and just appends
# .so on Linux, so it dlopens "libleptonica-1.85.0.dll.so" / "libtesseract55.dll.so"
# from a "x64/" subdir of CustomSearchPath. Noble ships the same ABI under different
# names (liblept.so.5 from leptonica 1.82, libtesseract.so.5), so symlink them into
# the names the loader expects. Mirrors electron-app/scripts/bundle-ocr-mac.sh.
# The loader picks "x64/" for every 64-bit process, arm64 included; only the multiarch library folder differs.
RUN LIBDIR="/lib/$([ "${TARGETARCH:-amd64}" = arm64 ] && echo aarch64 || echo x86_64)-linux-gnu" && \
    mkdir -p /app/x64 && \
    ln -sf "$LIBDIR/liblept.so.5"      /app/x64/libleptonica-1.85.0.dll.so && \
    ln -sf "$LIBDIR/libtesseract.so.5" /app/x64/libtesseract55.dll.so

# The loader uses [DllImport("libdl")] to call dlopen itself. glibc 2.34+ folded libdl
# into libc.so.6 and only the libdl.so.2 compat stub remains; the unversioned libdl.so
# linker symlink only ships in libc6-dev. Provide it at the runtime path so the bare
# "libdl" P/Invoke resolves without dragging in the dev package.
RUN LIBDIR="/lib/$([ "${TARGETARCH:-amd64}" = arm64 ] && echo aarch64 || echo x86_64)-linux-gnu" && \
    ln -sf "$LIBDIR/libdl.so.2" "$LIBDIR/libdl.so"

# Verify FFmpeg has VAAPI support
RUN /usr/lib/jellyfin-ffmpeg/ffmpeg -hwaccels 2>/dev/null | grep -q vaapi && echo "VAAPI support confirmed" || echo "WARNING: No VAAPI support"
# On amd64 a build without VAAPI encoders fails here, as it always did; Jellyfin's arm64 build has none.
RUN if [ "${TARGETARCH:-amd64}" = amd64 ]; then \
        /usr/lib/jellyfin-ffmpeg/ffmpeg -encoders 2>/dev/null | grep vaapi && echo "VAAPI encoders confirmed"; \
    else echo "No VAAPI encoders on ${TARGETARCH} (Jellyfin builds them for amd64 only)"; fi

# Create working directories
RUN mkdir -p /app/work/uploads /app/work/output /app/work/logs

# The image description the in-container updater checks a server release against (Snacks/Services/Updates/
# ContainerRelease.cs): a release that needs another image level, .NET major version or jellyfin-ffmpeg build asks for a
# new image instead of updating in place. Raise SNACKS_IMAGE_LEVEL whenever the image changes in a way a release may
# depend on (a new package, a new system library); build-server-tarballs.sh reads it from here.
ARG SNACKS_IMAGE_LEVEL=1
RUN mkdir -p /etc/snacks && \
    dotnet_major="$(ls /usr/share/dotnet/shared/Microsoft.NETCore.App | sort -V | tail -n 1 | cut -d. -f1)" && \
    printf '{\n  "imageLevel": %s,\n  "dotnetMajor": %s,\n  "jellyfinFfmpeg": "%s",\n  "arch": "%s"\n}\n' \
        "${SNACKS_IMAGE_LEVEL}" "${dotnet_major}" "${JELLYFIN_FFMPEG_VERSION}" \
        "$([ "${TARGETARCH:-amd64}" = arm64 ] && echo arm64 || echo x64)" > /etc/snacks/image.json && \
    cat /etc/snacks/image.json

# The release-signing public key the in-container updater trusts (ECDSA P-256, PEM). Snacks/release-signing.pub is empty
# until the owner commits the public half of the release key; an image built without one only shows the update notice.
# SNACKS_RELEASE_PUBKEY_B64 replaces it for throwaway test images.
ARG SNACKS_RELEASE_PUBKEY_B64=
COPY Snacks/release-signing.pub /etc/snacks/release-signing.pub
RUN if [ -n "${SNACKS_RELEASE_PUBKEY_B64}" ]; then echo "${SNACKS_RELEASE_PUBKEY_B64}" | base64 -d > /etc/snacks/release-signing.pub; fi && \
    chmod 644 /etc/snacks/release-signing.pub

# Use the SDK image to build the application. It runs on the build machine's own platform (BUILDPLATFORM) for every
# target: the publish below is portable IL (UseAppHost=false, no runtime identifier) whose native NuGet assets cover both
# linux-x64 and linux-arm64, so a multi-arch build compiles once, natively, and only the runtime stage above is emulated.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Snacks/Snacks.csproj", "Snacks/"]
RUN dotnet restore "./Snacks/Snacks.csproj"
COPY . .
WORKDIR "/src/Snacks"
RUN dotnet build "./Snacks.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
# The same publish build-server-tarballs.sh makes for the in-container updater, with the same manifest.json naming its
# version (the supervisor runs the newer of this /app and a downloaded release).
RUN dotnet publish "./Snacks.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false && \
    printf '{\n  "version": "%s"\n}\n' "$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' /src/Snacks/Snacks.csproj | head -n 1)" > /app/publish/manifest.json

# Final stage/image
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY Snacks/entrypoint.sh /app/entrypoint.sh
COPY Snacks/supervisor-lib.sh /usr/local/lib/snacks/supervisor-lib.sh
RUN chmod +x /app/entrypoint.sh && chmod 644 /usr/local/lib/snacks/supervisor-lib.sh

# Set environment variables — use jellyfin-ffmpeg paths
ENV ASPNETCORE_URLS=http://+:6767
ENV SNACKS_WORK_DIR=/app/work
ENV FFMPEG_PATH=/usr/lib/jellyfin-ffmpeg/ffmpeg
ENV FFPROBE_PATH=/usr/lib/jellyfin-ffmpeg/ffprobe
# Tells Snacks it runs in a container: its update notice gives the docker compose command, and under this image's
# supervisor (entrypoint.sh) the in-container updater installs releases that fit the image without a new one.
# The Unraid templates override it with SNACKS_INSTALL_KIND=unraid (HOST_OS=Unraid, if Unraid sets it, also counts).
ENV SNACKS_INSTALL_KIND=docker
# VAAPI driver — auto-detection will try both iHD and i965 at runtime
# Set via deploy-compose.yml or leave unset for auto-detection

# Default to root for /dev/dri access on NAS devices (QNAP, Synology). Set
# PUID/PGID at runtime to drop privileges and own /app/work as that uid/gid.
RUN mkdir -p /app/work/uploads /app/work/output /app/work/logs

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=40s --retries=3 \
    CMD curl -f http://localhost:6767/api/health || exit 1

ENTRYPOINT ["/app/entrypoint.sh"]
