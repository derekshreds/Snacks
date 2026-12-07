# R8 rules for the release build. Media3, OkHttp, Coil and kotlinx-serialization ship their own consumer rules; these
# keep what this app reaches by name or reflection on top of them.

# kotlinx-serialization: the generated serializers of the app's @Serializable wire shapes.
-keepattributes *Annotation*, InnerClasses, Signature, EnclosingMethod
-dontnote kotlinx.serialization.AnnotationsKt
-keepclassmembers @kotlinx.serialization.Serializable class com.snacks.player.tv.** {
    *** Companion;
    *** INSTANCE;
    kotlinx.serialization.KSerializer serializer(...);
}
-keep,includedescriptorclasses class com.snacks.player.tv.**$$serializer { *; }
-keepclasseswithmembers class com.snacks.player.tv.** {
    kotlinx.serialization.KSerializer serializer(...);
}

# Media3: DefaultMediaSourceFactory finds the HLS source factory by reflection.
-keep class androidx.media3.exoplayer.hls.HlsMediaSource$Factory { <init>(...); }

# OkHttp's optional platform integrations are not on Android.
-dontwarn org.conscrypt.**
-dontwarn org.bouncycastle.**
-dontwarn org.openjsse.**
