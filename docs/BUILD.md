# Build and distribution

Build Windows on x64 Windows using the .NET 10 SDK. Install a JDK 17 for Android, Android SDK Platform 36, Build Tools 35.0.0, and Android SDK Platform Tools for physical-device installation. Configure `JAVA_HOME` and `ANDROID_HOME` for the build. Build-time SDK and dependency downloads can use internet access. Installed applications communicate locally.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1
```

The script runs Windows loopback tests, publishes a self-contained x64 executable and ZIP with runtime notices, runs Android unit tests and assembles a debug APK. It writes the SHA-256 values of the published packages to `artifacts/gallery/SHA256SUMS.txt`. Use `-WindowsOnly`, `-AndroidOnly`, `-DotnetPath` or `-GradlePath` for targeted builds and standalone SDK installs. `-Arm64` requests an additional Windows ARM64 publication.

| Artifact | Path relative to `artifacts/gallery` |
| --- | --- |
| Windows x64 EXE | `PocketDrive.Desktop-win-x64/PocketDrive.Desktop.exe` |
| Windows x64 portable ZIP | `PocketDrive.Desktop-win-x64.zip` |
| Windows ARM64 EXE | `PocketDrive.Desktop-win-arm64/PocketDrive.Desktop.exe` |
| Windows ARM64 portable ZIP | `PocketDrive.Desktop-win-arm64.zip` |
| Android debug APK | `PocketDrive-debug.apk` |

Run `adb install -r .\artifacts\gallery\PocketDrive-debug.apk` from the workspace root with USB debugging authorized on the phone. See the [physical test procedure](TESTING.md) for safe test inputs and startup commands.

Gradle's `:app:assembleRelease` and `:app:bundleRelease` produce release outputs. To distribute a release, use Android Studio's Generate Signed Bundle/APK flow or the Android SDK signing tools. Store the signing key and its passwords outside the workspace. [Android app signing](https://developer.android.com/studio/publish/app-signing)

## Places checks

The script also runs the WPF synthetic tests and includes map and library notices in the Windows ZIPs. Use `dotnet run --project windows/PocketDrive.Desktop.Tests -c Release -- --benchmark` for the 100,000-row profile-switch benchmark. Set POCKETDRIVE_PLACES_BENCHMARK=1 for the separate Windows and JVM SQL benchmarks. To force a fresh JVM run use `:app:testDebugUnitTest --rerun-tasks`. Run `:app:lint` separately. The standard assembly task generates an unsigned release APK unless signing is supplied externally. Keep signing material out of this repository.

Run `gradle -PplacesRuntimeTests :app:testDebugUnitTest --tests "*PlacesDeviceTest"` from android with JDK 17 to execute the platform fixtures in Robolectric with Android 29 and 34. The first run requires build-time downloads of the test framework images. Run `gradle :app:assembleDebugAndroidTest` to build the instrumentation APK. On an authorized disposable Android test device run `gradle :app:connectedDebugAndroidTest`. This installs an app under the same package name, so use a test device with no real pairing or media. Host tests do not qualify as physical acceptance.
