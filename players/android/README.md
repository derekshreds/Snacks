# Snacks for Fire TV and Android TV

The Snacks player for Amazon Fire TV and for Android TV and Google TV devices, written in Kotlin with Compose for TV and
Media3. Package `com.snacks.player.tv`, version 1.5.0.

One app, two builds (product flavors) with the same code, package, version and signing key, so either installs over the
other and keeps its sign-in:

- **`firetv`**: for Fire TV. It declares no launcher banner, because Fire OS squeezes one into its square tile.
- **`androidtv`**: for NVIDIA Shield, Google TV devices and TVs with Android TV or Google TV built in. It adds the 16:9
  launcher banner those launchers draw, and on Android 13 and later it delivers Back the way Fire OS does
  (`src/androidtv/AndroidManifest.xml` says why).

How the app names itself (Settings › About, the device name and platform the server sees) follows the device it runs on,
not the build: an Amazon device is a Fire TV, any other an Android TV.

## Requirements

- JDK 17 and the Android SDK (platform 35, build-tools 35.0.0). Point `local.properties` at the SDK (`sdk.dir=…`).
- A Fire TV on Fire OS 6 or later, or an Android TV or Google TV device on Android 7.1 or later (API 25 is the minimum).
  Tested on Fire OS 7.7 (Android 9).

## Build

Use the wrapper in this folder, one flavor per run:

```
./gradlew assembleFiretvRelease --no-daemon      # app/build/outputs/apk/firetv/release/app-firetv-release(-unsigned).apk
./gradlew assembleAndroidtvRelease --no-daemon   # app/build/outputs/apk/androidtv/release/app-androidtv-release(-unsigned).apk
./gradlew assembleFiretvDebug --no-daemon        # app/build/outputs/apk/firetv/debug/app-firetv-debug.apk
./gradlew testFiretvDebugUnitTest --no-daemon    # unit tests (no TV or server needed)
```

`gradle.properties` keeps the Gradle and Kotlin daemons small for a Mac with 8 GB of RAM: enough for one flavor's
compile. `assembleRelease` or `assembleDebug` compile both flavors at once and can run out of memory there.

The release build is shrunk with R8 and carries a baseline profile, so it starts much faster than the debug build.

Now Playing's visualizer uses the desktop Player's shaders (`players/desktop/renderer/js/music/visuals/engine.js`).
After changing them, run `python3 scripts/sync-visual-shaders.py` to rewrite `VisualsShaders.kt`; `MusicVisualsTest`
fails while the two differ.

The focus and scrolling tests run real Compose layouts on the JVM with Robolectric; its first run downloads an Android
runtime jar (about 330 MB, into `~/.m2`), later runs work offline. The live-server tests run only when `SNACKS_LIVE_URL`
and `SNACKS_LIVE_STATE` are set.

## Sign a release

Create `~/.snacks-firetv-signing.properties` (it is read only if it exists; nothing is ever generated for you):

```
storeFile=/Users/you/keys/snacks-release.jks
storePassword=…
keyAlias=snacks
keyPassword=…
```

Use an absolute path for `storeFile`. With the file present, the release builds write signed
`app-firetv-release.apk` and `app-androidtv-release.apk`; without it, unsigned ones. Both builds use this one key. Keep
the keystore safe: updates must be signed with the same key.

## Install on a Fire TV

1. On the Fire TV: Settings → My Fire TV → Developer options → turn on ADB debugging and Apps from Unknown Sources
   (on newer Fire OS, "Install unknown apps" for the app you install with).
2. Either:
   - **adb** from a computer on the same network: `adb connect <tv-ip>:5555`, then `adb install -r app-firetv-release.apk`; or
   - **Downloader** (from the Amazon Appstore): enter a URL where you host the APK and install it.
3. Snacks appears under Your Apps & Channels. Open it, enter your Snacks server's address, sign in and pick a profile.

## Install on an Android TV or Google TV device

1. Turn on the device's developer options and USB or network debugging. The menus differ between makers.
2. Either:
   - **adb** from a computer: `adb install -r app-androidtv-release.apk` (over the network, `adb connect` first, to the address the
     device's debugging setting shows); or
   - an installer app you have allowed to install unknown apps, with a URL where you host the APK.
3. Open Snacks from the apps row, enter your Snacks server's address, sign in and pick a profile.

## Third-party material

`THIRD-PARTY-NOTICES.txt` lists what ships in the app: the Inter typeface (UI and subtitles, as the desktop player's
text subtitles use the UI face) under the SIL Open Font License 1.1 (its licence text ships inside the APK under
`assets/third-party/`), and the AndroidX, Compose, Media3, OkHttp, kotlinx and Coil libraries under the Apache
License 2.0.
