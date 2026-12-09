# Building and releasing Snacks

This guide is for contributors and release maintainers building Snacks from source.
End users installing a published desktop package or Docker image do not need these tools.

## Supported build targets

| Target | Host used to build it | Output |
|---|---|---|
| ASP.NET Core web app | Windows, macOS, or Linux | `dotnet run` or a published backend directory |
| Windows desktop | Windows x64 | NSIS installer under `electron-app/dist/` |
| macOS desktop | Apple silicon macOS 11+ | DMG (and the ZIP macOS self-update uses) under `electron-app/dist/` |
| Linux desktop | Linux x64 or arm64, or macOS with Docker | AppImage, deb and tar.gz (x64 and arm64) under `electron-app/dist/` |
| Docker / NAS | Docker Buildx host | Multi-arch Linux container image (amd64 + arm64) |

The backend targets .NET 10 and the desktop wrapper uses Electron 43. Use Node.js 22 LTS
or newer for repository tooling.

## Common setup

Install:

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js 22 LTS or newer](https://nodejs.org/)
- Git
- FFmpeg and FFprobe when running the media pipeline or packaging a desktop build

From the repository root:

```bash
dotnet restore Snacks.sln
npm --prefix electron-app ci
dotnet build Snacks.sln --configuration Release
dotnet test Snacks.sln --configuration Release --no-build --verbosity minimal
npm --prefix electron-app run check
```

`npm run check` validates the Electron entry points, browser modules, HTML/API documentation,
and release-version synchronization.

Tests that need FFmpeg (real encodes, the optional media server's playback engine, its thumbnails and previews) skip
without one. Point `FFMPEG_PATH` and `FFPROBE_PATH` at a full build to run them, for example the bundled
`electron-app/ffmpeg/ffmpeg` on macOS, or the Docker image's jellyfin-ffmpeg (`/usr/lib/jellyfin-ffmpeg/ffmpeg`) on
Linux, which is what CI installs.

## Run the web application

```bash
dotnet run --project Snacks/Snacks.csproj
```

The default standalone URL is `http://localhost:6767`. Runtime state is stored under the
platform-specific Snacks application-data directory unless `SNACKS_WORK_DIR` is set.

For an isolated development instance:

```bash
SNACKS_WORK_DIR=/tmp/snacks-dev \
ASPNETCORE_URLS=http://127.0.0.1:16767 \
dotnet run --project Snacks/Snacks.csproj
```

Useful live checks:

```bash
curl -fsS http://127.0.0.1:16767/api/health
curl -fsS http://127.0.0.1:16767/openapi/v1.json
node scripts/validate-openapi.mjs http://127.0.0.1:16767/openapi/v1.json
```

## Windows desktop build

### Requirements

- Windows 10 or 11, x64
- .NET 10 SDK that bundles runtime 10.0.13 or newer (SDK 10.0.402 / 10.0.113 or later; check with
  `dotnet msbuild Snacks/Snacks.csproj -getProperty:BundledNETCoreAppPackageVersion`)
- Node.js 22 or newer
- Current NVIDIA, Intel, or AMD drivers when testing hardware encoding
- gyan.dev's FFmpeg 8.1.x `full_build` (8.1.2 or newer), e.g. `ffmpeg-8.1.2-full_build.zip` from
  the [release archive](https://github.com/GyanD/codexffmpeg/releases)

Place both executables and the zip's licence files here (all four ship in the app's `resources\ffmpeg\`):

```text
electron-app/ffmpeg/ffmpeg.exe
electron-app/ffmpeg/ffprobe.exe
electron-app/ffmpeg/LICENSE        (the zip may name it LICENSE.txt)
electron-app/ffmpeg/README.txt
```

Both build scripts stop when LICENSE or README.txt is missing and write a `SOURCE.txt` beside them
(`electron-app/scripts/ffmpeg-notices-win.bat`: the version and where its source is). On macOS,
`bundle-ffmpeg-mac.sh` writes the Mac FFmpeg's `LICENSE.txt` (GPL-3.0), `SOURCE.txt` and `licenses/`
(each bundled Homebrew library's licence files) the same way.

Use a numbered 8.1.x release, not gyan.dev's `ffmpeg-release-full` link or a git build:
`release-full` is now FFmpeg 9, which the desktop build has not been validated against.
`build-installer.bat` and `build-electron.bat` run `scripts/validate-ffmpeg-version.mjs`, which
refuses an FFmpeg older than 8.1.2 — the release that fixes the MagicYUV decoder overflow
(PixelSmash, CVE-2026-8461) — a git build whose version can't be compared, or one without
`zscale` and `libvorbis`.

Native package builds run `scripts/validate-ffmpeg-inventory.mjs` before packaging and fail if
the staged FFmpeg does not advertise the baseline `libx264`, `libx265`, and `libsvtav1`
encoders. Optional Advanced Video implementations such as libaom and rav1e are discovered at
runtime and are not packaging requirements.

They also run `scripts/validate-advanced-templates.mjs`, which builds every Advanced Video
quick-start template from the settings UI module and fails if a template has dangling profile
references, if the expert template drifts from `examples/advanced-video-policy.json`, or if
the generated C# fixture (`Snacks.Tests/Video/Fixtures/quick-start-templates.json`) is stale —
the JS templates are the single source of truth; regenerate the fixture with
`node scripts/validate-advanced-templates.mjs --write` after changing them.

`scripts/test-advanced-video-ui.mjs` unit-tests the pure display logic in the Advanced Video
settings module (plain-language rule sentences, byte humanization, policy import id-remapping)
and runs in both native package builds as well.

### Development launch

```cmd
run-electron-dev.bat
```

The script publishes a self-contained `win-x64` backend into `electron-app/backend/`, verifies
the FFmpeg binaries, and starts Electron without creating an installer.

### Installer

```cmd
build-installer.bat
```

The resulting installer is written to `electron-app/dist/`. It contains the Electron shell,
self-contained .NET runtime and backend, FFmpeg/FFprobe, application icons, and shortcuts.

The installer build supports optional Authenticode signing:

```text
signing/snacks-signing.pfx
signing/password.txt
```

`password.txt` contains only the PFX password and both files must stay out of source control.
When the certificate is absent, the script creates an unsigned installer. `create-cert.bat`
can generate a self-signed development certificate; public releases should use a trusted
code-signing certificate.

## macOS desktop build

### Requirements

- Apple silicon Mac running macOS 11 or later
- .NET 10 SDK
- Node.js 22 or newer
- Xcode command-line tools (`xcode-select --install`)
- Homebrew packages used only on the build machine:

```bash
brew install tesseract leptonica
```

Build FFmpeg and stage it in `electron-app/ffmpeg` (rerun when FFmpeg is updated or this script changes):

```bash
electron-app/scripts/build-ffmpeg-mac.sh
```

The script builds the FFmpeg release Homebrew's `ffmpeg@8` formula ships, with the same
configure options and Homebrew dependency libraries, plus `libzimg` (the `zscale` filter used
for HDR→SDR tonemapping), `libvorbis` (Ogg Vorbis music) and `libplacebo` (`--enable-vulkan`,
`--enable-libplacebo`, `--enable-libshaderc`: the only tone mapper in this build that applies
Dolby Vision metadata, which Dolby Vision profile 5 needs to convert). Stock Homebrew FFmpeg has
none of them, and plain `ffmpeg` is now FFmpeg 9, which the desktop build has not been validated
against. It installs the Homebrew build dependencies (`libplacebo`, `vulkan-loader`,
`vulkan-headers`, `shaderc` and `molten-vk` among them), verifies the source tarball's SHA-256,
builds in `~/Library/Caches/snacks-ffmpeg-build` (override with `SNACKS_FFMPEG_BUILD_DIR`; the
path must not contain spaces), and bundles the result with `bundle-ffmpeg-mac.sh`. The bundle
adds an `@executable_path` rpath, so FFmpeg finds the bundled Vulkan loader, and ships MoltenVK
(Vulkan on Metal) with its own manifest in `electron-app/ffmpeg/vulkan/icd.d/`. The app points
`VK_DRIVER_FILES` at that manifest (`electron-app/main.js`), so no system Vulkan is needed. The
script stops if `libplacebo` is missing, cannot apply Dolby Vision (`apply_dolbyvision`), or
MoltenVK was not bundled. `build-mac.sh` refuses an FFmpeg older than 8.1.2 (the release that
fixes the MagicYUV decoder overflow, PixelSmash, CVE-2026-8461) or one without `zscale` and
`libvorbis`. It does not check for `libplacebo`, so run this script again before a release
build.

### DMG build

```bash
./build-mac.sh
```

The script:

1. Clears prior `electron-app/backend/` and `electron-app/dist/` output.
2. Bundles FFmpeg's non-system dylib dependencies and rewrites them to relative paths.
3. Publishes the backend as self-contained `osx-arm64`.
4. Bundles Tesseract, Leptonica, and their non-system dylib dependencies.
5. Runs Electron Builder and writes the DMG to `electron-app/dist/`.

The resulting application is self-contained; end users do not need Homebrew, .NET, FFmpeg,
Tesseract, or Leptonica installed.

### Signing and notarization

Unsigned local builds work without Apple credentials. For distribution, join the Apple Developer
Program, install a **Developer ID Application** certificate through Xcode, create an app-specific
password, and find the ten-character Team ID in the Apple developer account.

Create the gitignored `electron-app/.env.mac.local` file:

```bash
export CSC_NAME="Developer ID Application: Your Name (TEAMID)"
export APPLE_ID="you@example.com"
export APPLE_APP_SPECIFIC_PASSWORD="xxxx-xxxx-xxxx-xxxx"
export APPLE_TEAM_ID="ABCD123456"
```

`build-mac.sh` sources that file automatically. Electron Builder signs the application and the
`electron-app/scripts/notarize.js` hook submits it through Apple's `notarytool`. If signing or
notarization variables are missing, the corresponding step is skipped; users must normally use
**Control-click → Open** the first time they launch an unsigned build.

Verify a distribution build:

```bash
codesign --verify --deep --strict --verbose=2 electron-app/dist/mac-arm64/Snacks.app
spctl --assess --type execute --verbose=4 electron-app/dist/mac-arm64/Snacks.app
xcrun stapler validate electron-app/dist/Snacks-*-arm64.dmg
```

Never commit `.env.mac.local`, certificates, passwords, or notarization credentials.

## Linux desktop build

`build-linux.sh` builds tar.gz, deb and AppImage packages for x64 and arm64, for the Snacks server app and for
Snacks Player (`players/desktop`, skipped when absent):

```bash
./build-linux.sh                    # both apps, x64 and arm64
./build-linux.sh snacks arm64       # one app, one architecture
```

- **On a Linux host** (x64 or arm64) it runs directly. It needs Node.js 22+ and the .NET 10 SDK; electron-builder
  brings its own fpm for the .deb on both architectures.
- **On macOS** it publishes the backend on the Mac (dotnet cross-publishes for `linux-x64` and `linux-arm64`) and
  packages in the `electronuserland/builder:22` container, on a copy of the app, so the Mac's `node_modules` are never
  replaced. Docker is required; the container is amd64 and runs emulated on Apple silicon.

The server app's backend is a self-contained publish for `linux-<arch>` staged in `electron-app/stage/linux-<arch>/`
(gitignored), so the macOS/Windows staging in `electron-app/backend` and `electron-app/ffmpeg` is never touched.

Its FFmpeg is the Docker image's: jellyfin-ffmpeg 7.1.4-3, Jellyfin's portable GPL builds (`linux64`, `linuxarm64`).
`electron-app/scripts/fetch-ffmpeg-linux.sh <arch>` downloads it into a new temporary folder, checks it against the
SHA-256 pinned in the script (taken from Jellyfin's published checksums), copies `ffmpeg`, `ffprobe`, a `SOURCE.txt`
(the GPL notice and where the source is) and a `LICENSE.txt` (the GPL-3.0 text, `electron-app/licenses/GPL-3.0.txt`,
gnu.org's copy, checked against its SHA-256) into `electron-app/ffmpeg-linux/<arch>/` (gitignored), and deletes the
download; the packages carry both files beside the binaries. `build-linux.sh` runs it when that folder is empty, checks the version, filters, encoders and the `vaapi`
hwaccel where the binary can run (natively, or in an amd64 or arm64 container on a Mac), and deletes the fetched FFmpeg
and the staging folder once the packages are built; an FFmpeg you stage there yourself is used and kept. Three pins move
together: the script's `JELLYFIN_FFMPEG_VERSION` (with its SHA-256 values), `Snacks/Dockerfile`'s and
`.github/workflows/ci.yml`'s `jellyfin-ffmpeg7=7.1.4-3*`. The app passes the bundled `ffmpeg` and `ffprobe` to the
backend as it does on Windows and macOS; `FFMPEG_PATH` and `FFPROBE_PATH` in the app's environment take precedence.

Subtitle OCR uses the distribution's Tesseract and Leptonica (`libtesseract5`, which the .deb recommends); without them
only OCR is unavailable. Outputs go to `electron-app/dist/` and `players/desktop/dist/`, with the update metadata
(`latest-linux.yml`, `latest-linux-arm64.yml`; `player-linux.yml`, `player-linux-arm64.yml`).

## Desktop updates and release metadata

Both desktop apps update through electron-updater from the releases of `derekshreds/Snacks`, and every release
carries both apps:

| App | Update files in each release | How it finds the update |
|---|---|---|
| Snacks (server app) | `latest.yml`, `latest-mac.yml`, `latest-linux.yml`, `latest-linux-arm64.yml` | The backend's release check names the version; the app downloads exactly that release (on a cluster worker, the master's target). |
| Snacks Player | `player.yml`, `player-mac.yml`, `player-linux.yml`, `player-linux-arm64.yml` (publish channel `player`) | GitHub's latest release, then its `player*.yml`. |

Every release must therefore include the Player's `player*.yml` files, even when the Player did not change, or Player
updates stop until the next release that has them. All builds run electron-builder with `--publish never`; the publish
configuration only creates draft releases, and uploading is done by hand (or by the `Release` workflow, which also
creates a draft only).

Automatic installing is opt-in in both apps. Where an app cannot replace itself it shows the update notice with a
download link instead:

- **macOS:** only builds signed with a Developer ID update themselves (macOS also needs the `.zip` beside the DMG).
- **Windows:** on (`"snacksUpdater": { "windowsSelfUpdate": true }` in both apps' `package.json`, the one switch). An
  update is installed only when it is signed by the same certificate as the running app (`windows-signature.js`): its
  thumbprint, or one listed in `snacksUpdater.windowsSignerThumbprints` (list a renewed certificate there one release
  before it signs anything). Windows' verdict may be Valid or, for the self-signed certificate, untrusted root; the
  latter also needs the app's own Authenticode check (image hash and PKCS#7 signature, no trust store) to pass. Unsigned
  and development builds only show the notice. The server app is a per-machine install, so it installs only after a
  person clicks **Restart**: it starts the installer elevated first (Windows' administrator prompt, every update) and
  quits only once the installer started; a refused prompt leaves Snacks running. A Windows worker reports "needs a
  click" to its master. The Player installs per user without a prompt; an all-users install follows the server app's rule.
- **Linux:** the AppImage and the .deb update themselves (the .deb asks for an administrator password); the tar.gz
  only shows the notice. The AppImage uses electron-builder's static runtime (`toolsets.appimage`), so it needs neither
  libfuse2 nor zlib's development files on the user's system. The .deb installs electron-builder's AppArmor profile
  (`/etc/apparmor.d/snacks`, `snacks-player`: `userns` for the app) where AppArmor supports it, so the Chromium sandbox
  works on Ubuntu 24.04. The AppImage cannot install one, so there electron-builder's launcher starts it with
  `--no-sandbox`; both apps then start normally and say so once, with the fix (`linux-sandbox.js`; README, "Linux:
  AppImage and AppArmor"). The apps never add `--no-sandbox` themselves.

Before an update installs, the server app winds down: once the download is ready and the install is due (a click on
Restart, or a worker under a master that allows automatic updates), no new local encode starts, a master dispatches
nothing, and a worker refuses new jobs and reports "updating". Running encodes, transfers and playback finish; the
install follows the last one at once. Switching automatic updates off, or the target going away, lifts the hold.

The server app's release check (GitHub's "latest release", at most every 12 hours) runs on standalone instances and
masters only; set `SNACKS_UPDATE_CHECK=false` for test, CI and e2e instances that must make no outbound request.

### Container updates (no new image)

Docker and Unraid containers install server releases themselves (`ContainerUpdateService`; the entrypoint's supervisor,
`Snacks/supervisor-lib.sh`). Each release carries, per architecture, `snacks-server-<version>-linux-<arch>.tar.gz`, its
`.manifest.json` (size, SHA-256, and what it needs from the image: `SNACKS_IMAGE_LEVEL` and `JELLYFIN_FFMPEG_VERSION`
from `Snacks/Dockerfile`, the .NET major version) and `.manifest.json.sig`. `./build-server-tarballs.sh` builds them into
`dist-server/`; the `Release` workflow does too and attaches them to the draft.

- **Signing key (once, by the owner):** `openssl ecparam -name prime256v1 -genkey -noout -out snacks-release.key`, then
  `openssl ec -in snacks-release.key -pubout -out Snacks/release-signing.pub`. Commit `Snacks/release-signing.pub` (the
  image pins it; while it is empty, containers only show the notice). Store the private key's PEM as the repository
  secret `SNACKS_RELEASE_SIGNING_KEY` (or `SNACKS_RELEASE_SIGNING_KEY` / `SNACKS_RELEASE_SIGNING_KEY_FILE` for a local
  build) and keep `snacks-release.key` out of the repository.
- **Image level:** raise `SNACKS_IMAGE_LEVEL` in the Dockerfile whenever the image changes in a way a release may depend
  on; older images then ask for a new image instead of installing it.
- **Turning it off:** `SNACKS_CONTAINER_UPDATES=false` (the image's own app runs; the notice gives the image command).

## Docker image and NAS deployment

Build a local image without publishing it:

```bash
docker buildx build \
  --tag snacks:local \
  --load \
  --provenance=false \
  --sbom=false \
  -f Snacks/Dockerfile .
```

The published image is multi-arch: `linux/amd64` and `linux/arm64`. `TARGETARCH` selects the architecture-specific
lines: on arm64 the image installs Jellyfin's arm64 FFmpeg and leaves out the Intel VAAPI drivers, which exist for amd64
only. The SDK stage runs on the build machine's own platform (`--platform=$BUILDPLATFORM`) and publishes portable IL, so
a multi-arch build compiles once natively and only the runtime stage runs under emulation for the other architecture.

To build both architectures without publishing (needs a `docker-container` buildx builder, which the script creates):

```bash
./build-and-export.sh           # Step 1: linux/amd64 + linux/arm64, cache only, nothing pushed
./build-and-export.sh load      # this machine's architecture only, loaded as derekshreds/snacks-docker:local
```

Use `deploy-compose.yml` as the maintained QNAP-oriented deployment example. Change the media,
config, and log host paths before starting it. `unraid/snacks.xml` and `unraid/README.md` contain
the Unraid-specific template and GPU instructions.

### Maintainer publishing script

```bash
./build-and-export.sh push      # macOS / Linux
```

```cmd
build-and-export.bat push       :: Windows (build-and-export.bat alone runs Step 1)
```

Step 2 is the publishing operation. After an explicit `PUSH` confirmation it builds both architectures (from Step 1's
cache) and pushes one multi-arch manifest per tag, `latest` and the project version, to:

- `derekshreds/snacks-docker`
- `derekshreds/snacksweb`

Authenticate with `docker login` first and confirm the version synchronization check passes. Both scripts use the
buildx builder `snacks-builder` (`SNACKS_BUILDX_BUILDER` names another). Check the pushed manifest with
`docker buildx imagetools inspect derekshreds/snacks-docker:<version>`.

**Dev tag only:** `./build-and-export-dev.sh` (macOS / Linux) or `build-and-export-dev.bat` (Windows) builds and pushes
`derekshreds/snacks-docker:dev` and nothing else, for testing on a NAS before a release. The `.sh` builds amd64 by
default; pass `arm64` or `all` for the other architecture or both.

## Versioning

`<Version>` in `Snacks/Snacks.csproj` is the release-version source of truth. After changing it:

```bash
node scripts/sync-version.mjs
node scripts/sync-version.mjs --check
```

The script synchronizes Electron metadata, lockfile metadata, Docker publishing metadata,
README display text, and the HTML documentation. Do not hand-edit those generated version values.

## End-to-end scenarios

The real-process harness in `e2e/` generates synthetic media and exercises FFprobe, FFmpeg,
SQLite persistence, cluster transfer, restart recovery, queue priority, and high-volume scans.
See `e2e/README.md` for requirements and outputs.

```bash
cd e2e
./scenarios/01-sweep-memory.sh
./scenarios/02-cluster-dispatch.sh
./scenarios/03-restart-resume.sh
./scenarios/04-priority.sh
```

Run representative real files separately—especially HDR, image subtitles, unusual containers,
and each hardware encoder family available for a release.

## Repository map

```text
Snacks/
├── Snacks/                     ASP.NET Core backend and web UI
│   ├── Controllers/            MVC pages and HTTP endpoints
│   ├── Data/                   EF Core context, repositories, and migrations
│   ├── Hubs/                   SignalR real-time events
│   ├── Models/                 Configuration, queue, media, and cluster contracts
│   ├── Services/               Transcoding, scanning, routing, cluster, and integrations
│   ├── Views/                  Razor UI
│   ├── wwwroot/                JavaScript, CSS, assets, and the HTML handbook
│   └── Dockerfile              Runtime container image
├── Snacks.Tests/               Unit and integration tests
├── electron-app/               Electron wrapper, packaging config, and frontend tests
├── e2e/                        Synthetic real-process scenarios
├── docs/                       Repository documentation and screenshots
├── release-notes/              Versioned implementation notes
├── scripts/                    Version and OpenAPI validation tools
├── unraid/                     Unraid template and instructions
├── deploy-compose.yml          QNAP/NAS deployment example
├── build-installer.bat         Windows installer build
├── build-mac.sh                Apple silicon DMG build
├── build-linux.sh              Linux packages (AppImage, deb, tar.gz) for x64 and arm64
├── build-server-tarballs.sh    Signed server releases for the Docker image's in-container updater
├── build-release.sh            Every Mac-buildable release package into release-out/<version>/
├── build-release.bat           Both Windows installers into release-out\<version>\
├── build-and-export.sh          Docker multi-arch build (Step 1) and publish (Step 2, macOS/Linux)
├── build-and-export.bat         The same for Windows
├── build-and-export-dev.sh      Build and push only the :dev tag (macOS/Linux)
└── build-and-export-dev.bat     The same for Windows
```

## Releasing

1. **On the Mac:** bump the version (`<Version>` in `Snacks/Snacks.csproj`, then `node scripts/sync-version.mjs`),
   and move both players to the same new version together, even when one has no changes: the Player's `version` in
   `players/desktop/package.json` (and the two matching entries at the top of its `package-lock.json`), and the TV app's
   `versionName` in `players/android/app/build.gradle.kts`, with its `versionCode` raised by one. Write
   `release-notes/vX.Y.Z.md`, commit and push.
2. **`./build-release.sh`** builds everything a Mac can into `release-out/<version>/`: the Mac apps (arm64), both apps'
   Linux packages (x64 and arm64), the server tarballs for the in-container updater, the TV APKs
   (`Snacks-FireTV-<versionName>.apk` and `Snacks-AndroidTV-<versionName>.apk` from `players/android`, signed builds
   only), and checks the Docker image (cache only). It checks
   tools, versions, disk and which signing material is present first (never its contents), flags what is unsigned,
   and prints each step's time and peak disk. `--only mac|linux|docker|tarballs|firetv` re-runs one step (`firetv`
   builds both APKs); `--skip-firetv` leaves both APKs out.
   The Linux step peaks at about 8 GB of disk. The Docker step's 8 GB is a lower bound (the arm64 image alone); a
   two-arch Docker build on a Mac needs at least about 10 GB free.
3. **On Windows: `build-release.bat`** builds and signs both Windows installers into its own `release-out\<version>\`.
4. **On GitHub:** upload every file of both folders to the `vX.Y.Z` release, names unchanged, with the release notes as
   its description; push the Docker image (`./build-release.sh --only docker --push`); check the draft and publish.

Both folders are flat, hold only files that belong on the release (packages, `latest*.yml` and `player*.yml`,
`*.blockmap`, the server tarballs with their manifests and signatures, the Fire TV APK), and share no file name: the checksums are
`SHA256SUMS-mac-linux.txt` and `SHA256SUMS-windows.txt`. Every release carries both apps' update files for every
platform, the Player's included even when it did not change. `--publish` on either script does the upload instead,
with the one draft rule `scripts/release-draft.sh` (and the `.bat`'s copy of it) applies: a published `vX.Y.Z` stops
it; otherwise it creates the draft "Snacks X.Y.Z" with the notes file, or refreshes an existing draft's notes, and
uploads with `--clobber`, so the Mac, Windows and the `Release` workflow (the optional backup for Linux and Docker) can
run in any order.

## Release checklist

1. Update `<Version>` in `Snacks/Snacks.csproj` and run the synchronization script.
2. Update release notes and confirm documentation describes changed behavior.
3. Run release build, .NET tests, Electron checks, FFmpeg inventory validation, and both package vulnerability audits.
4. Run the OpenAPI validator against a production-mode local instance.
5. Run relevant E2E scenarios and representative real-media tests.
6. Build the target installer or image on its native build host.
7. Verify signatures/notarization where applicable and smoke-test the packaged artifact.
8. Publish only after inspecting the final version, generated filenames, and repository status.

The GitHub Actions workflow in `.github/workflows/ci.yml` repeats the portable build, test,
security, documentation, and OpenAPI checks for pushes and pull requests. Its test step runs on Ubuntu 24.04 with the
Docker image's jellyfin-ffmpeg7 installed, so the FFmpeg-backed tests run there against the FFmpeg Linux installs use.
The workflow and `Snacks/Dockerfile` pin the same package version (`jellyfin-ffmpeg7=7.1.4-3*`): change both together,
and expect both to fail the day Jellyfin's noble repository no longer lists it. The workflow trusts Jellyfin's signing
key only when its fingerprint is the one pinned in the step (`JELLYFIN_KEY_FINGERPRINT`; update it there if Jellyfin
rotates the key), and refreshes only the Ubuntu archive and Jellyfin's apt source.
