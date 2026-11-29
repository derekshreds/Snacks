# Unraid Template

`snacks.xml` is a Community Applications template for installing Snacks on Unraid.

## Install (manual, no CA submission required)

1. In the Unraid web UI, go to **Docker** → **Add Container**.
2. In the **Template** dropdown at the top, paste this URL:
   ```
   https://raw.githubusercontent.com/derekshreds/Snacks/master/unraid/snacks.xml
   ```
3. Adjust the **Media Library** path to your share (default `/mnt/user/Media`).
4. Apply. Web UI is at `http://YOUR-UNRAID-IP:6767`.

The template uses **host networking** so the cluster's UDP broadcast discovery can reach the LAN. Bridge mode would silently break clustering.

## Hardware acceleration

- **Intel iGPU / AMD GPU** — `/dev/dri` is passed through by default. Unraid has the `video` and `render` groups, so privileged mode is not needed (unlike QNAP).
- **NVIDIA** — install the *Nvidia-Driver* plugin from CA, then on this container set:
  - **Extra Parameters**: `--runtime=nvidia`
  - Add a variable `NVIDIA_VISIBLE_DEVICES` = `all`
  - Add a variable `NVIDIA_DRIVER_CAPABILITIES` = `compute,video,utility`

## Paths

| Container | Default host path |
|-----------|-------------------|
| `/app/work/uploads` | `/mnt/user/Media` |
| `/app/work/config`  | `/mnt/user/appdata/snacks/config` |
| `/app/work/logs`    | `/mnt/user/appdata/snacks/logs` |
| `/app/work/app`     | `/mnt/user/appdata/snacks/app` (server updates Snacks installs itself; optional) |

With **Install updates automatically** on (Settings → System → Updates), Snacks installs server releases inside the container and keeps them in `/app/work/app`. A release that needs a new image shows **update ready** on the Docker tab as before; the Community Applications "Auto Update Applications" plugin can apply those on a schedule.

## Media server (optional)

Snacks can also stream your library to the Snacks Player app (see the [in-app guide](../Snacks/wwwroot/docs/index.html#media-server)). It is off by default. Transcoded output is the same either way; while it is on, replacing or deleting a file someone is watching waits up to `PlaybackLeaseWaitSeconds` (120 s), and batch encodes may yield the CPU to playback.

- **New install:** use `snacks-media-server.xml` instead of `snacks.xml`:
  ```
  https://raw.githubusercontent.com/derekshreds/Snacks/master/unraid/snacks-media-server.xml
  ```
  It is the same container with two additions:
  - **Media Server** (`SNACKS_MEDIA_Enabled=true`) pins the module on.
  - **Transcode Cache** (`/app/work/transcode-cache`) holds disposable video segments, 20 GB by default.
- **One container, two templates:** both templates are named `Snacks`, so Unraid saves either one as the same container (`my-Snacks.xml`). Switching templates edits that container: your paths and variables are kept where the new template has the same field and replaced where it differs. Install only one of them.
- **Existing install:** either
  - enable it in **Settings → Media Server**, then add a **Path** `/app/work/transcode-cache` to keep the cache out of the container image; or
  - add the variable `SNACKS_MEDIA_Enabled` = `true` to pin it on.
- **Libraries** must be inside the **Media Library** path (`/app/work/uploads`). Add more shares as extra paths below it, for example `/mnt/user/Movies` → `/app/work/uploads/movies` (read-only is fine).
- **Players** connect to `http://YOUR-UNRAID-IP:6767`; host networking needs no extra port.
  - Players outside your network need control-panel sign-in, **Allow players outside my local network**, and your own HTTPS reverse proxy that sends `X-Forwarded-For` (a proxy without it makes every client look local).
  - `SNACKS_TRUSTED_PROXIES` (the proxy's own address) lets sign-in throttling, and a cluster master's view of nodes that come through the proxy, see the real client address; it does not make anyone local.
- **More settings:** any media server setting can be pinned with another variable named `SNACKS_MEDIA_<Property>`, for example `SNACKS_MEDIA_TranscodeCacheMaxGb` = `50`. A pinned setting shows a lock in the GUI.
- **Hardware:** `/dev/dri` and the NVIDIA settings above apply as they are.
- **Batch encodes yield to playback** only when the container may raise their priority again: add `--cap-add=SYS_NICE` to **Extra Parameters** (with `--runtime=nvidia` if you use it). It has no effect when `PUID`/`PGID` are set (the entrypoint drops capabilities when it switches user). Without it, batch encodes keep their priority while someone watches.
- **RAM disk cache:** Unraid's `/tmp` is the RAM root filesystem and is not empty, so Snacks refuses it as a cache folder. Use a new, empty folder such as `/tmp/snacks-transcode-cache`, and set `SNACKS_MEDIA_TranscodeCacheMaxGb` below the RAM you can spare (the cache evicts only above its limit; it does not watch free space).

| Container | Default host path (media server template) |
|-----------|-------------------|
| `/app/work/transcode-cache` | `/mnt/user/appdata/snacks/transcode-cache` (better: a cache-pool or SSD path) |

### Playback nodes (cluster playback)

Another Snacks container in the cluster can encode the media server's playback chunks (see the [in-app guide](../Snacks/wwwroot/docs/index.html#cluster-playback)).

- Use the normal `snacks.xml` template: the node never runs the media server, and needs no extra path, port or variable (except for the private-CA case and the optional chunk folder below).
- Set it up as a cluster node (role, shared secret), then turn on **Settings → Cluster → Accept playback chunks**. It is off by default and has no environment variable; it is saved in the node's `config/cluster.json`.
- For shared storage, give the node the same library share (read-only is fine) and list it in the node's shared-storage input paths. Without shared storage the node reads sources from the master over HTTP (the master's web port).
- A node with `/dev/dri` or an NVIDIA GPU passed in encodes playback chunks with that GPU (Quick Sync, VAAPI or NVENC) once the encoder's startup self-test passed, and with libx264 otherwise; the cluster dashboard's PLAYBACK line names the encoder of each device. These GPU playback encoders have not been run on real hardware by the maintainers yet.
- Behind an HTTPS master with a private CA, add a **Path** with a CA bundle file (the public roots plus your CA) and a **Variable** `SSL_CERT_FILE` naming it inside the container; see [cluster playback in the in-app guide](../Snacks/wwwroot/docs/index.html#cluster-playback). Point a node's master URL at the master's own address. If it must go through a reverse proxy in front of the master (SWAG, Nginx Proxy Manager …), add the **Variable** `SNACKS_TRUSTED_PROXIES` on the master with the proxy's address and make the proxy send `X-Forwarded-For`: otherwise the master records the node at the proxy's address and the cluster does not work through it, batch or playback. A VPN between the servers is the other way to encrypt.
- The node keeps a chunk's segments in `/app/work/playback-chunks` inside the container until the master fetched them (at most 2 GB, at most 2 minutes after a chunk), so they land in Unraid's fixed-size `docker.img`. If it is small, add a **Path** for `/app/work/playback-chunks` (a cache-pool folder) or `--tmpfs /app/work/playback-chunks:size=3g` in **Extra Parameters** (RAM).
