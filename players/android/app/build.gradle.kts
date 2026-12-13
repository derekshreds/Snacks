import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.android)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
}

android {
    namespace = "com.snacks.player.tv"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.snacks.player.tv"
        minSdk = 25
        targetSdk = 35
        // Raised for a build the TV gets, so the launcher re-reads the tile (name, icon) on an update.
        versionCode = 10
        versionName = "1.6.0"
    }

    // The owner signs: a release is signed only when ~/.snacks-firetv-signing.properties exists
    // (storeFile, storePassword, keyAlias, keyPassword); otherwise it builds unsigned. No key is ever made here.
    val signing = File(System.getProperty("user.home"), ".snacks-firetv-signing.properties")
    if (signing.isFile) {
        val props = Properties().apply { signing.inputStream().use { load(it) } }
        signingConfigs {
            create("release") {
                storeFile = file(props.getProperty("storeFile"))
                storePassword = props.getProperty("storePassword")
                keyAlias = props.getProperty("keyAlias")
                keyPassword = props.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        debug {
            // The Snacks mark ships exactly as drawn: AAPT never re-encodes PNGs.
            isCrunchPngs = false
            buildConfigField("boolean", "PERF", "true")
        }
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            isCrunchPngs = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            if (signing.isFile) signingConfig = signingConfigs.getByName("release")
            buildConfigField("boolean", "PERF", "false")
        }
        // A local timing build, never shipped: the release build (minified, not debuggable) with the frame log, the timing
        // switches and the debug launch extras (PERF), signed with the existing debug key (~/.android/debug.keystore) so it
        // installs over the debug build and keeps its sign-in.
        create("benchmark") {
            initWith(getByName("release"))
            signingConfig = signingConfigs.getByName("debug")
            matchingFallbacks += listOf("release")
            buildConfigField("boolean", "PERF", "true")
        }
    }

    // One app, two builds: Fire TV, and Android TV (NVIDIA Shield, Google TV devices, TVs with Android TV or Google TV built
    // in). The same code, package, version and signing key, so either installs over the other and keeps its sign-in. They
    // differ only in src/androidtv, where those platforms differ from Fire OS: the launcher banner, and Back on Android 13+
    // (its manifest says why). How the app names itself follows the device it runs on, not the build (DeviceIdentity).
    flavorDimensions += "device"
    productFlavors {
        create("firetv") { dimension = "device" }
        create("androidtv") { dimension = "device" }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    testOptions {
        unitTests.isReturnDefaultValues = true
        // Focus and scroll behaviour runs real Compose layouts on the JVM (Robolectric).
        unitTests.isIncludeAndroidResources = true
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.ktx)
    implementation(libs.androidx.lifecycle.viewmodel.compose)

    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.foundation)
    implementation(libs.tv.material)

    implementation(libs.media3.exoplayer)
    implementation(libs.media3.exoplayer.hls)
    implementation(libs.media3.ui)
    implementation(libs.media3.session)

    implementation(libs.okhttp)
    implementation(libs.kotlinx.serialization.json)
    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.coil.compose)

    testImplementation(libs.junit)
    testImplementation(libs.okhttp.mockwebserver)
    testImplementation(libs.robolectric)
    testImplementation(platform(libs.compose.bom))
    testImplementation(libs.compose.ui.test.junit4)
    debugImplementation(libs.compose.ui.test.manifest)
}

tasks.withType<Test>().configureEach {
    // The live-server suite runs only when SNACKS_LIVE_URL (and SNACKS_LIVE_STATE) are set; the normal run stays offline.
    listOf("SNACKS_LIVE_URL", "SNACKS_LIVE_STATE").forEach { name -> System.getenv(name)?.let { environment(name, it) } }
    // Never let the live suite be skipped as up to date: it checks a running server.
    if (System.getenv("SNACKS_LIVE_URL") != null) outputs.upToDateWhen { false }
}
