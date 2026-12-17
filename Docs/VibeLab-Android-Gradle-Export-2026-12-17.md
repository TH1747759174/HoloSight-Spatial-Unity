# VibeLab Unity Android Gradle Export

Export date: 2026-12-17 13:53:09
Target repository: `E:\VibeLabRepos\HoloSight-Spatial-Gradle`

## Result

- SDK / XR route and application entry: preserved from the source project
- Host platform: Windows
- Unity: `6000.3.25f1`
- Backend / ABI: IL2CPP / arm64-v8a
- Application ID: `com.holosight.spatialdemo`
- Android SDK: min 29 / target 36
- NDK: `27.2.12479018`
- `libil2cpp.so` SHA-256: `acd1a4d0a3e1f3cda49c7af35a7b7ecc029f1f11c06f1c27d20f1b5f4a45936e`
- Pre-slim APK native libraries: 18
- Post-slim APK native libraries: 18
- Default debug certificate SHA-256: `37dab2a56dda0f0bc22cf20f3b2b89fa951c446883ef20d436083adf5c5785bb`
- Final Gradle verification: `:unityLibrary:buildIl2Cpp SKIPPED`
- Page-size policy: `warn`
- Target file count: 652

## Validation Warnings

- before.apk/libCameraRenderingPlugin.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libPICO_TOBAPI.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libPicoAmbisonicDecoder.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libPicoAudioRouter.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libPicoAudioSDKUnityNativePlugin.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libpvrcapturelib.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libpxrplatformloader.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libpxrplatformloader4j.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libspatial_pack_loader.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libspatialadapter_backend.so has LOAD alignment 0x1000, below 0x4000
- before.apk/libtobservice.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libCameraRenderingPlugin.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libPICO_TOBAPI.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libPicoAmbisonicDecoder.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libPicoAudioRouter.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libPicoAudioSDKUnityNativePlugin.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libpvrcapturelib.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libpxrplatformloader.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libpxrplatformloader4j.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libspatial_pack_loader.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libspatialadapter_backend.so has LOAD alignment 0x1000, below 0x4000
- after.apk/libtobservice.so has LOAD alignment 0x1000, below 0x4000
- unityLibrary\src\main\assets\SpatialAdapterExport\Assets\SpatialDemo\Scenes\SpatialTestDemo.unity.glb exceeds GitHub's 50 MB warning threshold

## Boundaries

- The target repository contains no APK, AAB, keystore, `local.properties`,
  generated module-root build caches, `unityLibrary/symbols`, or `Il2CppOutputProject`.
- The target repository's `.git` directory was preserved.
- This workflow did not commit, push, or add Git LFS.
- Local Gradle validation does not replace PICO headset runtime validation.
- Local validation does not prove cloud build success.

## Unity Automatic Rewrites

- export: modified: Assets/Editor/SpatialAdapterResourceData.asset
- export: modified: Assets/SpatialDemo/Materials/SD_TapRippleCyan.mat
