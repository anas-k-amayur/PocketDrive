# Build and distribution

Build Windows on x64 Windows using the .NET 10 SDK. Install a JDK 17 for Android, Android SDK Platform 36, Build Tools 35.0.0, and Android SDK Platform Tools for physical-device installation. Configure `JAVA_HOME` and `ANDROID_HOME` for the build. Build-time SDK and dependency downloads can use internet access. Installed applications communicate locally.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1
```

The script runs Windows loopback tests, publishes a self-contained x64 executable and ZIP with runtime notices, runs Android unit tests and assembles a debug APK. It writes the SHA-256 values of the available packages to `artifacts/phase0/SHA256SUMS.txt`. Use `-WindowsOnly`, `-AndroidOnly`, `-DotnetPath` or `-GradlePath` for targeted builds and standalone SDK installs. `-Arm64` requests an additional Windows ARM64 publication.

| Artifact | Path relative to `artifacts/phase0` |
| --- | --- |
| Windows x64 EXE | `PocketDrive.Desktop-win-x64/PocketDrive.Desktop.exe` |
| Windows x64 portable ZIP | `PocketDrive.Desktop-win-x64.zip` |
| Windows ARM64 EXE | `PocketDrive.Desktop-win-arm64/PocketDrive.Desktop.exe` |
| Windows ARM64 portable ZIP | `PocketDrive.Desktop-win-arm64.zip` |
| Android debug APK | `PocketDrive-Phase0-debug.apk` |

Run `adb install -r .\artifacts\phase0\PocketDrive-Phase0-debug.apk` from the workspace root with USB debugging authorized on the phone. See the [physical test procedure](TESTING.md) for safe test inputs and startup commands.

Gradle's `:app:assembleRelease` and `:app:bundleRelease` produce release outputs. To distribute a release, use Android Studio's Generate Signed Bundle/APK flow or the Android SDK signing tools. Store the signing key and its passwords outside the workspace. [Android app signing](https://developer.android.com/studio/publish/app-signing)
