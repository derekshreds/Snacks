<p align="center">
  <a href="https://snacksvideo.com/">
    <img src="snacks.ico" alt="Snacks" width="88">
  </a>
</p>

<h1 align="center">Snacks</h1>

<p align="center"><strong>Locally hosted. Lightly toasted.</strong></p>

<p align="center">
  An open-source, self-hosted transcoder for video and music libraries.<br>
  Scan, analyze, remux, encode, verify, and automate from one polished interface.<br>
  Optionally, stream the library to the Snacks Player app with the built-in media server.
</p>

<p align="center">
  <a href="https://github.com/derekshreds/Snacks/releases/latest"><img src="https://img.shields.io/github/v/release/derekshreds/Snacks?style=flat-square&color=8b5cf6" alt="Latest release"></a>
  <a href="https://github.com/derekshreds/Snacks/actions/workflows/ci.yml"><img src="https://github.com/derekshreds/Snacks/actions/workflows/ci.yml/badge.svg" alt="CI status"></a>
  <a href="https://hub.docker.com/r/derekshreds/snacks-docker"><img src="https://img.shields.io/docker/pulls/derekshreds/snacks-docker?style=flat-square&logo=docker&logoColor=white" alt="Docker pulls"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/derekshreds/Snacks?style=flat-square" alt="MIT License"></a>
  <a href="https://discord.com/invite/DT3nWdq4av"><img src="https://img.shields.io/badge/Discord-Join%20the%20community-5865f2?style=flat-square&logo=discord&logoColor=white" alt="Join the Snacks Discord"></a>
</p>

<p align="center">
  <a href="https://snacksvideo.com/">Website</a> ·
  <a href="https://snacksvideo.com/docs/">Documentation</a> ·
  <a href="Snacks/wwwroot/docs/index.html">Offline guide</a> ·
  <a href="https://github.com/derekshreds/Snacks/releases/latest">Downloads</a> ·
  <a href="https://discord.com/invite/DT3nWdq4av">Discord</a>
</p>

<p align="center">
  <a href="https://snacksvideo.com/">
    <img src="docs/images/dashboard.jpg" alt="Snacks encode dashboard showing storage savings, files encoded, encode time, compression, workload, and recent encodes" width="100%">
  </a>
</p>

> [!NOTE]
> **New in 3.0:** an optional **media server** streams your movies, shows, and music to **Snacks Player**, the new desktop app, and **Snacks for Fire TV**. It brings profiles and PINs, Direct Play, adaptive quality, HDR, subtitles, and transcodes spread across your cluster. It is off by default, and a transcoder-only install works exactly as before. See **Optional media server** below and the [v3.0.0 release notes](release-notes/v3.0.0.md).

## The library handles itself

Point Snacks at a video or music library, choose a preset, and let it do the repetitive work. It evaluates each file against the selected targets, skips media that is already suitable, and remuxes or transcodes everything else using the best available hardware path.

<table>
  <tr>
    <td><b>Automate the library</b><br>Watch folders, configurable scans, change detection, and transfer-safe processing keep new media moving without babysitting.</td>
    <td><b>Use the hardware already there</b><br>NVIDIA, Intel, AMD, Apple VideoToolbox, and software encoders are detected and selected automatically.</td>
  </tr>
  <tr>
    <td><b>Choose intent, not FFmpeg flags</b><br>Start with Space Saver, Balanced, Quality First, Max Compatibility, or a custom preset.</td>
    <td><b>See the entire pipeline</b><br>Live progress, queue controls, savings analytics, health checks, and per-file logs stay in one interface.</td>
  </tr>
  <tr>
    <td><b>Recover instead of giving up</b><br>Snacks validates outputs and can retry through progressively safer decode, subtitle, and software fallbacks.</td>
    <td><b>Scale beyond one machine</b><br>Run standalone or distribute jobs across an authenticated cluster with automatic node discovery.</td>
  </tr>
  <tr>
    <td><b>Watch it too</b><br>The optional media server plays the library in Snacks Player, with profiles, PINs, and parental controls.</td>
    <td><b>Play anything, anywhere in the house</b><br>Direct Play when the device can, Direct Stream or a transcode when it can't, with adaptive quality, HDR, and subtitles.</td>
  </tr>
</table>

<details>
<summary><strong>Take a closer look at the interface</strong></summary>

<br>

<table>
  <tr>
    <td width="50%">
      <img src="docs/images/queue.jpg" alt="Snacks queue with cluster status and first-run guidance" width="100%"><br>
      <sub><strong>Queue and onboarding.</strong> Current work, node status, and the next useful action.</sub>
    </td>
    <td width="50%">
      <img src="docs/images/presets.jpg" alt="Snacks quality preset selection in the settings interface" width="100%"><br>
      <sub><strong>Presets with an escape hatch.</strong> Start simple, then tune codecs, audio, subtitles, and file handling.</sub>
    </td>
  </tr>
  <tr>
    <td colspan="2">
      <img src="docs/images/cluster.jpg" alt="Snacks distributed encoding and cluster security settings" width="100%"><br>
      <sub><strong>Distributed encoding.</strong> Configure standalone, coordinator, and worker nodes from the same interface.</sub>
    </td>
  </tr>
</table>

</details>

## Install Snacks

| Docker / NAS | Windows | macOS | Linux desktop |
|---|---|---|---|
| QNAP, Synology, Unraid, and Linux hosts (amd64 and arm64) | Native installer for Windows 10/11 | Native Apple silicon DMG for macOS 11+ | AppImage, .deb and tar.gz for x64 and arm64 |
| [Docker Hub](https://hub.docker.com/r/derekshreds/snacks-docker) · [Setup guide](https://snacksvideo.com/docs/#quick-start) | [Download latest](https://github.com/derekshreds/Snacks/releases/latest) | [Download latest](https://github.com/derekshreds/Snacks/releases/latest) | [Download latest](https://github.com/derekshreds/Snacks/releases/latest) |

**Snacks Player**, the desktop app for the optional media server, is on the same [releases page](https://github.com/derekshreds/Snacks/releases/latest) for Windows, macOS and Linux. So are **Snacks for Fire TV** and **Snacks for Android TV**, APKs you sideload onto a Fire TV or an Android TV or Google TV device. All need Snacks v3.0.0 or later with the media server turned on.

New releases show a notice in the apps. Turn on **Install updates automatically** (off by default) in Settings and the signed macOS app, the Windows app, the AppImage and the .deb update themselves (the .deb asks for your password; on Windows you click **Restart** and approve the administrator prompt, and only updates signed with the same certificate as your install are accepted). The Linux tar.gz shows the notice with a download link instead. Before an update installs, Snacks finishes the encodes that are running and starts no new ones; the queue carries on after the restart.

**Linux: AppImage and AppArmor.** Ubuntu 24.04 and later block the user namespaces Chromium's sandbox needs unless an app has an AppArmor profile. The .deb installs one and runs sandboxed. The AppImage cannot, so on those systems it starts without the sandbox and says so once. To run it sandboxed, use the .deb, or allow the AppImage where you keep it (replace the path; repeat for Snacks Player):

```bash
printf 'abi <abi/4.0>,\ninclude <tunables/global>\nprofile snacks-appimage /home/*/Applications/Snacks-*.AppImage flags=(unconfined) {\n  userns,\n}\n' \
  | sudo tee /etc/apparmor.d/snacks-appimage && sudo apparmor_parser -r /etc/apparmor.d/snacks-appimage
```

<details>
<summary><strong>Docker Compose quick start</strong></summary>

```yaml
services:
  snacks:
    image: derekshreds/snacks-docker:latest
    container_name: snacks
    network_mode: host
    volumes:
      - /path/to/media:/app/work/uploads
      - ./snacks/config:/app/work/config
      - ./snacks/logs:/app/work/logs
    environment:
      - ASPNETCORE_ENVIRONMENT=Production
      - SNACKS_WORK_DIR=/app/work
      - FFMPEG_PATH=/usr/lib/jellyfin-ffmpeg/ffmpeg
      - FFPROBE_PATH=/usr/lib/jellyfin-ffmpeg/ffprobe
    devices:
      - /dev/dri:/dev/dri
    restart: unless-stopped
```

Then open `http://YOUR-SERVER-IP:6767`.

- Change `/path/to/media` to the library path on the host.
- Remove `devices` when no Intel or AMD GPU is being passed through.
- QNAP commonly requires `privileged: true` for `/dev/dri` access.
- NVIDIA in Docker requires the NVIDIA Container Toolkit and runtime configuration.
- Host networking allows automatic cluster discovery across the LAN.
- Until sign-in is enabled (**Settings → Security**), Snacks only answers clients on local-network addresses. Enable it before port-forwarding or reverse-proxying Snacks to the internet.
- Update with `docker compose pull && docker compose up -d`, or turn on **Install updates automatically** under **Settings → System → Updates**: the container then downloads signed server releases into `/app/work/app` (mount it, as the compose file does, to keep them when the container is recreated) and, after you click **Restart**, finishes its running encodes and restarts into them. If an update does not start, it goes back to the previous version. A release that needs a new image still asks for `docker compose pull`. Nothing gets the Docker socket. `SNACKS_CONTAINER_UPDATES=false` turns it off. The release check is anonymous and can be turned off there too.

See the [complete Docker/NAS guide](https://snacksvideo.com/docs/#quick-start) or the included [`deploy-compose.yml`](deploy-compose.yml). Unraid users can start with [`unraid/snacks.xml`](unraid/snacks.xml).

</details>

## How it works

1. **Scan** — FFprobe inventories codec, bitrate, resolution, streams, and duration.
2. **Decide** — the selected preset determines whether each file should be skipped, remuxed, or encoded. The opt-in Advanced Video layer can instead select reusable profiles with ordered source-property rules. Analyze mode previews those decisions without queueing work.
3. **Process** — FFmpeg uses hardware acceleration when available and software when it is not.
4. **Verify** — Snacks checks every result. The default Smaller Only policy rejects larger outputs; an Advanced quality profile can explicitly use Always Keep when predictable quality matters more than final size.
5. **Repeat** — watch folders, integrations, notifications, and the API keep the workflow moving as the library changes.

> [!IMPORTANT]
> Originals are not replaced unless **Replace Original Files** is explicitly enabled. For a first run, use **Analyze**, keep replacement disabled, and write to a separate output directory.

## What is included

- Video and music pipelines with independent settings
- H.264, HEVC/H.265, and AV1 output
- Opt-in Advanced Video profiles with codec/resolution/bitrate rules, CRF/CQ/QP modes, exact runtime-detected encoders, guarded FFmpeg options, and cluster-aware routing
- MKV and MP4 containers
- Quality presets plus detailed video, audio, subtitle, crop, and file-handling controls, each one found by searching Settings (Ctrl/⌘ + K)
- NVIDIA NVENC, Intel QSV/VAAPI, AMD AMF/VAAPI, and Apple VideoToolbox support
- Automatic scanning, exclusions, change detection, and interrupted-transfer protection
- Persistent SQLite state across scans and restarts
- Live SignalR progress, queue management, encode analytics, diagnostics, and logs
- Dry-run directory analysis before anything is queued
- Distributed encoding with coordinator and worker roles; a restarted master follows the encodes its workers are still running, and a worker keeps a finished encode through its own restart until the master has it
- Plex and Jellyfin library rescans
- Sonarr, Radarr, Lidarr, TMDb, and TheTVDB connectivity, with a rescan in Sonarr, Radarr or Lidarr after Snacks replaces a file and an optional Sonarr or Radarr rename of it, so a codec in its name stays true
- Homarr dashboards through either a compact Snacks iFrame tile or the native Media Transcoding widget via a read-only Tdarr adapter
- Webhook, Discord, ntfy, and Apprise notifications
- API-key authentication, environment-variable configuration, OpenAPI, and health endpoints
- Optional media server (off by default): video and music libraries with TMDB metadata, profiles, households, PINs and parental controls, Direct Play, Direct Stream, and transcoding with adaptive quality, HDR and Dolby Vision, subtitles, seek thumbnails, automatic intro and credits detection for episodes, cluster playback, and watch history imported from Plex or Jellyfin
- Snacks Player, the desktop app for the media server, and Snacks for Fire TV and Android TV

<details>
<summary><strong>Advanced Video policies</strong></summary>

Advanced Video is opt-in and disabled by default — upgrading never changes existing settings or decisions, and the layer does nothing until you enable it. The settings panel shows the decision flow as plain-language cards and previews what a staged policy would do to your entire library — per-rule file counts, disk usage, and measured results from completed encodes included — before you apply anything. Policies export and import as plain JSON files for sharing. See the [in-app Advanced Video guide](https://snacksvideo.com/docs/#advanced-video) and the [AV1 quality-policy example](examples/advanced-video-policy.json).

<p align="center">
  <img src="docs/images/advanced-flow.png" alt="Advanced Video decision flow: plain-language rule cards with live per-rule file counts" width="720">
  <br>
  <img src="docs/images/advanced-impact.png" alt="Library impact preview with per-outcome counts, disk usage, and measured results" width="720">
</p>

</details>

<details>
<summary><strong>Hardware acceleration matrix</strong></summary>

| Encoder | Docker / Linux | Windows | macOS |
|---|:---:|:---:|:---:|
| NVIDIA NVENC | CUDA | CUDA | — |
| Intel | VAAPI | QSV | — |
| AMD | VAAPI | AMF | — |
| Apple VideoToolbox | — | — | H.264 / HEVC |
| Rockchip RK35xx (experimental, arm64) | MPP: H.264 / HEVC | — | — |
| Software | x264, x265, SVT-AV1 | x264, x265, SVT-AV1 | x264, x265, SVT-AV1 |

Every GPU in a machine is used (several NVIDIA cards, an iGPU next to a dedicated card); turn cards on or off with the **Hardware** button (or, on a cluster master, the gear) on the node's card in the Queue page's **Cluster** panel.

Apple silicon can use VideoToolbox for AV1 decoding where supported, but FFmpeg does not currently expose an AV1 VideoToolbox encoder. Snacks therefore pairs hardware decoding with SVT-AV1 software encoding for that path.

For NVIDIA containers, install the [NVIDIA Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html) on the host and use the NVIDIA runtime. Intel and AMD hosts can pass `/dev/dri` into the container.

</details>

<details>
<summary><strong>Automation, integrations, and API</strong></summary>

Everything needed for unattended operation is configurable from the UI, environment variables, or HTTP:

- Pin encoder settings with `SNACKS_SET_*`
- Configure auto-scan with `SNACKS_SCAN_*`
- Configure integrations with `SNACKS_INTEG_*`
- Pause and resume the queue, trigger scans, analyze directories, and enqueue media through the API
- Authenticate automation with `X-Api-Key` or a bearer token when sign-in is enabled
- Add the compact Snacks tile to Homarr, or point Homarr's Tdarr integration at Snacks for its native transcoding widget
- Subscribe to real-time state through SignalR

Homarr can display Snacks in two ways:

| Option | What it provides | Connection and credential |
|---|---|---|
| **Snacks compact tile** | A read-only, responsive iFrame with Stats, Queue, and Workers tabs | Each viewer's browser connects to Snacks using a scoped iframe URL generated under **Settings → Security → Iframe Access** |
| **Homarr Media Transcoding widget** | Homarr's native transcoding UI backed by Snacks queue, worker, and savings data | The Homarr server connects to Snacks through a **Tdarr** integration, using a Snacks API key when authentication is enabled |

See the [Homarr dashboard guide](https://snacksvideo.com/docs/#homarr) for complete setup steps, URL options, security notes, limitations, and troubleshooting for both choices.

Use the [operations and API guide](https://snacksvideo.com/docs/#api-basics) for examples, or inspect the hosted [OpenAPI specification](https://snacksvideo.com/openapi/v1.json).

</details>

<details>
<summary><strong>Build and contribute</strong></summary>

The backend and web interface require the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet restore Snacks.sln
dotnet test Snacks.sln
dotnet run --project Snacks/Snacks.csproj
```

Desktop packages use the Electron wrapper in `electron-app/`:

- `build-installer.bat` builds the Windows installer.
- `build-mac.sh` builds the Apple silicon DMG.
- `run-electron-dev.bat` starts the Windows desktop development environment.

The build scripts package the backend, FFmpeg, and required runtime components into the desktop
artifacts. See the repository's [complete build and release guide](docs/BUILDING.md) for FFmpeg
staging, Windows signing, macOS dylib bundling/notarization, Docker publishing, and release checks.
The [development and verification handbook](https://snacksvideo.com/docs/#development) contains
the shorter day-to-day workflow.

Bug reports and focused pull requests are welcome through [GitHub Issues](https://github.com/derekshreds/Snacks/issues).

</details>

<details>
<summary><strong>Optional media server</strong></summary>

Snacks can also stream your movies, shows, and music to the Snacks Player desktop app. It comes with profiles, households, PINs, parental controls, watch progress, adaptive quality, HDR passthrough or tone mapping, and subtitles.

- **Off by default:** a transcoder-only install creates no media database and runs no media work. Transcoded output is the same whether the media server is on or off; while it is on, replacing or deleting a file someone is watching waits up to `PlaybackLeaseWaitSeconds`, and batch encodes may yield the CPU to playback (see the [in-app guide](Snacks/wwwroot/docs/index.html#media-server)).
- **Turning it on:** use **Settings → Media Server**, or pin it with `SNACKS_MEDIA_Enabled=true`. Any other media setting can be pinned with `SNACKS_MEDIA_<Property>`.
- **Players** use the same port as the web UI (6767) and are limited to the local network unless you allow remote players behind your own HTTPS proxy.
- **Docker:** add [`docker-compose.media.yml`](docker-compose.media.yml), which pins the module on and maps a transcode-cache volume.
- **Unraid:** use [`unraid/snacks-media-server.xml`](unraid/snacks-media-server.xml).
- **Seek thumbnails, motion previews and resume frames** are made in the background on the CPU at the lowest priority (nice 19), one at a time, pausing while players need the encoders; they never touch the batch queue or its slots, and stay within their own disk limits (20 GB and 10 GB by default). Episodes' **intros and credits** are found the same way, from the sound each season shares, for **Skip Intro** and **Up Next** (up to 60 KB per episode, no limit). **Playback → Now playing, History, Encoders and Background jobs** show what plays, what played, how the encoders tested and what the background work does. See the [in-app guide](Snacks/wwwroot/docs/index.html#media-server).
- **Cluster playback:** cluster nodes can encode the media server's streams too, so a cluster serves many more simultaneous transcodes than one machine. Turn on **Accept playback chunks** on a node (off by default); batch encoding is unaffected, and a node never runs the media server itself. When a node freezes while a viewer waits on it, the master gives that video to another encoder instead of waiting out the node's timeouts. Upgrade the master and its nodes together. See the [in-app guide](Snacks/wwwroot/docs/index.html#cluster-playback).
- **Dolby Vision and Dolby audio:** the TV app tells the server which Dolby Vision profiles the TV shows and which audio it decodes or passes through to a receiver or soundbar. Direct Play then keeps Dolby Vision and AC-3, E-AC-3 (Atmos included), DTS or TrueHD as they are, and a stream keeps Dolby Vision and copies AC-3 and E-AC-3. Elsewhere Dolby Vision plays from its HDR10 or HLG base layer, or tone-mapped to SDR. Profile 5, which has no such base layer, converts where the server's FFmpeg has a tone mapper that applies Dolby Vision, such as Jellyfin's tonemapx in the Docker image or libplacebo in the Mac app. The server never refuses a title while something can still play it. See the [in-app guide](Snacks/wwwroot/docs/index.html#api-media-server).
- **Import watch history:** **Media Server → Import watch history** brings watched titles and resume points over from Plex or Jellyfin into the profiles you choose, or into new ones. It uses the connection under **Settings → Connections** and needs control-panel sign-in. It only adds: nothing watched in Snacks is un-marked, and a title someone un-watches in Snacks stays that way. A scheduled sync of the imported accounts is off by default. See the [in-app guide](Snacks/wwwroot/docs/index.html#media-server-watch-import).
- **Snacks Player** is the desktop app for macOS, Windows, and Linux. Download it from the [releases page](https://github.com/derekshreds/Snacks/releases/latest), enter `http://YOUR-SERVER-IP:6767`, and sign in with a player account created under **Media Server → Players & households**. It shows a cinema-style Home with Continue watching and My list, and handles profiles and PINs, adaptive HDR playback with subtitles, and music, with a visualizer that moves to the song (the TV app has it too).
- **Snacks for Fire TV** is the TV app, for Amazon Fire TV (Fire OS 6 or later). On the Fire TV, turn on **ADB debugging** and **Apps from Unknown Sources** under **Settings → My Fire TV → Developer options**. Then install the APK from the [releases page](https://github.com/derekshreds/Snacks/releases/latest), either with `adb connect <tv-ip>:5555` followed by `adb install -r <apk>`, or with the Downloader app and the APK's link. Open Snacks, enter `http://YOUR-SERVER-IP:6767`, and sign in with a player account.
- **Snacks for Android TV** is the same app for Android TV and Google TV devices (NVIDIA Shield, Google TV devices, TVs with Android TV or Google TV built in; Android 7.1 or later), with the wide launcher tile those devices show. Turn on the device's developer options and USB or network debugging (the menus differ between makers), then install `Snacks-AndroidTV-<version>.apk` with `adb install -r <apk>`, or with an installer app you have allowed to install unknown apps. The two APKs are one app with the same signing key, so either installs over the other and keeps its sign-in.

The [in-app guide](Snacks/wwwroot/docs/index.html#media-server) documents every setting and [API route](Snacks/wwwroot/docs/index.html#api-media-server).

</details>

## Documentation and support

- [Product website](https://snacksvideo.com/)
- [User guide and operations handbook](https://snacksvideo.com/docs/)
- [Offline HTML guide included in this repository](Snacks/wwwroot/docs/index.html)
- [Build and release guide](docs/BUILDING.md)
- [Unraid installation guide](unraid/README.md)
- [Latest release and desktop downloads](https://github.com/derekshreds/Snacks/releases/latest)
- [Docker Hub](https://hub.docker.com/r/derekshreds/snacks-docker)
- [Discord community](https://discord.com/invite/DT3nWdq4av)

## License

Snacks is available under the [MIT License](LICENSE).

<p align="center"><strong>Locally hosted. Lightly toasted.</strong></p>
