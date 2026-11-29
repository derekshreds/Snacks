# Written offer: LGPL source code in Snacks Player

Snacks Player 1.0.0 contains **GNU FriBidi 1.0.16** in object form. FriBidi is licensed under the GNU Lesser General Public
License, version 2.1 or (at your option) any later version (LGPL-2.1-or-later). The full licence text is in the app's
third-party notices (`renderer/vendor/THIRD-PARTY-NOTICES.txt` inside the app) and in `THIRD-PARTY-NOTICES/LGPL-2.1.txt` in
the Snacks Player sources. Snacks Player also contains **FFmpeg** (LGPL-2.1-or-later) as Electron ships it; see
[FFmpeg in Electron](#ffmpeg-in-electron).

## Where FriBidi is in the app

FriBidi is statically linked into JASSUB's WebAssembly subtitle renderer: `jassub-worker.wasm` and
`jassub-worker-modern.wasm` (the subtitle worker uses the second where the computer supports relaxed SIMD). The same files
also contain libass (ISC), FreeType 2.14.3 (FTL), HarfBuzz 8.5.0 (MIT-Modern-Variant) and Brotli 1.2.0 (MIT). Snacks Player
ships this WebAssembly as the npm package **jassub 2.5.23** distributes it, unmodified. They are separate files that the
app's subtitle worker loads at run time; the app's own code does not link them.

Both files ship outside the app's archive (`app.asar`), in `app.asar.unpacked/`, so that you can replace them:

- **macOS:** `Snacks Player.app/Contents/Resources/app.asar.unpacked/renderer/vendor/jassub/wasm/`
- **Windows:** `resources\app.asar.unpacked\renderer\vendor\jassub\wasm\` in the folder Snacks Player is installed in (the
  folder that holds `Snacks Player.exe`)
- **Linux (.deb):** `/opt/Snacks Player/resources/app.asar.unpacked/renderer/vendor/jassub/wasm/`
- **Linux (AppImage):** the same `resources/app.asar.unpacked/renderer/vendor/jassub/wasm/` path inside the AppImage. An
  AppImage is read-only: extract it, replace the files there, and start the extracted app (its `AppRun`).

You may replace them with your own compatible build, for example one made from modified FriBidi sources. A compatible build
is one whose imports and exports match the JavaScript glue that loads it (`renderer/vendor/jassub/wasm/jassub-worker.js`,
which stays inside `app.asar`), such as a build of the JASSUB source below.

## The corresponding source

The corresponding source is the JASSUB repository at the commit that matches jassub 2.5.23, together with its build scripts
and its `lib/` submodules:

- **JASSUB:** https://github.com/ThaUnknown/jassub, commit `482a2fed6c8976550f09383e90d92b6ac3360fc9`. The repository has no
  2.5.23 tag. This is the last commit before 2.5.23 was published; its `package.json` says 2.5.23, and its `src/` files are
  byte-identical to those the npm package carries.
- **Its `lib/` submodules at that commit:**

| Library | Commit | Version |
|---|---|---|
| FriBidi | `68162babff4f39c4e2dc164a5e825af93bda9983` | 1.0.16 (tag v1.0.16) |
| libass | `fbe73bf18bd98e3ba14ce6d5e4bd1ba202a25ef4` | 45 commits after 0.17.5 |
| FreeType | `0a0221a1347e2f1e07c395263540026e9a0aa7c7` | 2.14.3 (tag VER-2-14-3) |
| HarfBuzz | `30485ee8c3d43c553afb9d78b9924cb71c8d2f19` | 8.5.0 (tag 8.5.0) |
| Brotli | `028fb5a23661f123017c060daa546b55cf4bde29` | 1.2.0 (tag v1.2.0) |

You can fetch it yourself with git:

```sh
git clone https://github.com/ThaUnknown/jassub.git
cd jassub
git checkout 482a2fed6c8976550f09383e90d92b6ac3360fc9
git submodule update --init --recursive
```

This source accompanies the release on its GitHub release page: an archive of it (jassub at commit `482a2fed`, with its
`lib/` submodules) is attached to the GitHub release that carries this version of Snacks Player
(https://github.com/derekshreds/Snacks/releases), next to the installers and this offer. The written offer below is valid
for 3 years: at least three years after the last date on which we distribute Snacks Player 1.0.0.

## FFmpeg in Electron

Snacks Player 1.0.0 is built on **Electron 43.8.3**, which bundles **Chromium 150.0.7871.250**. Electron ships the FFmpeg
library built from Chromium (libffmpeg), in object form, under the GNU Lesser General Public License, version 2.1 or later.
Its licence text is the ffmpeg entry in `LICENSES.chromium.html`, which ships with the app. It is:

- **macOS:** `Snacks Player.app/Contents/Frameworks/Electron Framework.framework/Versions/A/Libraries/libffmpeg.dylib`
- **Windows:** `ffmpeg.dll`, in the folder that holds `Snacks Player.exe`
- **Linux:** `libffmpeg.so`, in the folder that holds the `snacks-player` executable

Its source is Chromium's `third_party/ffmpeg` at Chromium 150.0.7871.250, as Electron's release tag `v43.8.3` builds it.
Both are public:

- **Chromium:** https://chromium.googlesource.com/chromium/src, tag `150.0.7871.250` (its `third_party/ffmpeg`)
- **Electron:** https://github.com/electron/electron, tag `v43.8.3`

The written offer below covers this source too.

## The offer

For at least **three years** after the last date on which we distribute Snacks Player 1.0.0, the author of Snacks Player
(the copyright holder named in `LICENSE`) will give anyone who received a copy of it a complete, machine-readable copy of the
corresponding source listed above: FriBidi 1.0.16, and the rest of the source of JASSUB's WebAssembly (jassub 2.5.23 at
commit `482a2fed`, with its `lib/` submodules and build scripts); and the source of the FFmpeg library that Electron 43.8.3
ships (Chromium 150.0.7871.250's `third_party/ffmpeg`, as Electron's release tag `v43.8.3` builds it). We provide it as a
download at no charge, or on a medium customarily used for software interchange for no more than our cost of physically
making the copy.

To ask for it, open an issue at https://github.com/derekshreds/Snacks/issues titled
"LGPL source request: Snacks Player 1.0.0".

This offer does not limit any right the LGPL gives you, including the right to modify FriBidi or FFmpeg, and to rebuild
JASSUB's WebAssembly with your changes.
