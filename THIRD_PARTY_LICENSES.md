# Third-party software

PocketDrive builds with .NET / WPF and ASP.NET Core (MIT), the Windows and Android platform SDKs, and Gradle and Kotlin build tooling (Apache-2.0). Android uses OkHttp for HTTPS, AndroidX for scrolling and scheduled backup, and ZXing for QR scanning. Windows packages compiled with the self-contained runtime include .NET runtime files.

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
| AndroidX | [Apache-2.0 license and notices](https://github.com/androidx/androidx/blob/androidx-main/LICENSE.txt) |
| ZXing | [Apache-2.0 license](https://github.com/zxing/zxing/blob/master/LICENSE) |
| ZXing Android Embedded | [Apache-2.0 license](https://github.com/journeyapps/zxing-android-embedded/blob/master/COPYING) |
| QRCoder | [MIT license](https://github.com/Shane32/QRCoder/blob/5b9e5213b89adacf5354a7297b1c32ffb6507676/LICENSE.txt) |
| Microsoft.Data.Sqlite | [MIT license](https://github.com/dotnet/efcore/blob/main/LICENSE.txt) |
| SQLite / SQLitePCLRaw | [SQLite Public Domain](https://www.sqlite.org/copyright.html) / [Apache-2.0](https://github.com/ericsink/SQLitePCL.raw/blob/master/LICENSE.TXT) |

## Places

* [Natural Earth](https://www.naturalearthdata.com/about/terms-of-use/) 5.1.2 world boundaries and populated places are public domain. See [map data notices](docs/MAP_DATA_LICENSES.md).
* [MetadataExtractor 2.10.0](https://www.nuget.org/packages/MetadataExtractor/2.10.0), Copyright Drew Noakes 2002–2026, Apache License 2.0.
* [XmpCore 6.1.10.1](https://github.com/drewnoakes/xmp-core-dotnet#license), Copyright 2015–2021, derived from Adobe XMP SDK under the BSD 3-Clause license.
* AndroidX ExifInterface 1.4.2 uses the AndroidX Apache License 2.0. The Android debug APK includes the license in its assets.
* [Xerial SQLite JDBC 3.47.2.0](https://github.com/xerial/sqlite-jdbc) is used only for JVM tests.
* Instrumentation uses AndroidX Test runner 1.6.2 and AndroidX Test JUnit 1.2.1 under [Apache 2.0](https://github.com/android/android-test/blob/main/LICENSE). Optional host tests use [Robolectric 4.16.1](https://github.com/robolectric/robolectric/blob/master/LICENSE) under the MIT license. These test libraries stay out of the app APK.

The Windows distribution includes Apache-2.0.txt and XMP-BSD-3-Clause.txt. Review the complete SDK and runtime redistribution notices when preparing a signed production release.

## QRCoder

The MIT License (MIT)

Copyright (c) 2013-2025 Raffael Herrmann

Copyright (c) 2024-2025 Shane Krueger

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
