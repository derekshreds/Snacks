# Snacks for Fire TV

The Snacks player for Amazon Fire TV (and other Android TV devices), written in Kotlin with Compose for TV and Media3.
Package `com.snacks.player.tv`, version 1.2.0.

## Requirements

- JDK 17 and the Android SDK (platform 35, build-tools 35.0.0). Point `local.properties` at the SDK (`sdk.dir=…`).
- A Fire TV on Fire OS 6 or later (Android 7.1, API 25, is the minimum). Tested on Fire OS 7.7 (Android 9).

## Build

Use the wrapper in this folder:

```
./gradlew assembleDebug --no-daemon       # app/build/outputs/apk/debug/app-debug.apk
./gradlew assembleRelease --no-daemon     # app/build/outputs/apk/release/app-release(-unsigned).apk
./gradlew testDebugUnitTest --no-daemon   # unit tests (no TV or server needed)
```

The release build is shrunk with R8 and carries a baseline profile, so it starts much faster than the debug build.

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

Use an absolute path for `storeFile`. With the file present, `assembleRelease` writes a signed
`app-release.apk`; without it, an unsigned one. Keep the keystore safe: updates must be signed with the same key.

## Install on a Fire TV

1. On the Fire TV: Settings → My Fire TV → Developer options → turn on ADB debugging and Apps from Unknown Sources
   (on newer Fire OS, "Install unknown apps" for the app you install with).
2. Either:
   - **adb** from a computer on the same network: `adb connect <tv-ip>:5555`, then `adb install -r app-release.apk`; or
   - **Downloader** (from the Amazon Appstore): enter a URL where you host the APK and install it.
3. Snacks appears under Your Apps & Channels. Open it, enter your Snacks server's address, sign in and pick a profile.

## Third-party material

`THIRD-PARTY-NOTICES.txt` lists what ships in the app: the Inter typeface (UI and subtitles, as the desktop player's
text subtitles use the UI face) under the SIL Open Font License 1.1 (its licence text ships inside the APK under
`assets/third-party/`), and the AndroidX, Compose, Media3, OkHttp, kotlinx and Coil libraries under the Apache
License 2.0.
