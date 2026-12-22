# Third-party software

Phase 0 builds with .NET / WPF and ASP.NET Core (MIT), the Windows SDK projection shipped with .NET, Android SDK platform APIs under the Android SDK terms, and Gradle and Kotlin build tooling (Apache-2.0). The Android transfer client uses OkHttp (Apache-2.0), with Okio and the Kotlin standard library as runtime dependencies. Windows packages compiled with the self-contained runtime include .NET runtime files.

| Project | Terms |
| --- | --- |
| .NET runtime | [License and notices](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |
| ASP.NET Core | [MIT license](https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt) |
| WPF | [MIT license](https://github.com/dotnet/wpf/blob/main/LICENSE.TXT) |
| Android SDK | [SDK license terms](https://developer.android.com/studio/terms) |
| Kotlin | [Apache-2.0 license](https://github.com/JetBrains/kotlin/blob/master/license/LICENSE.txt) |
| Gradle | [Apache-2.0 license](https://github.com/gradle/gradle/blob/master/LICENSE) |
| OkHttp | [Apache-2.0 license](https://github.com/square/okhttp/blob/master/LICENSE.txt) |
| Okio | [Apache-2.0 license](https://github.com/square/okio/blob/master/LICENSE.txt) |

Review the complete SDK and runtime redistribution notices when preparing a signed production release.
