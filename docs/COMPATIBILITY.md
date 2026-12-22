# Phase 0 hardware compatibility

## Observed development host

| Item | Observed |
| --- | --- |
| Windows machine | HP Pro Tower 280 G9 PCI Desktop PC |
| Windows version | Windows 11 Pro x64, build 26200 |
| Network devices | Present PnP entries included a Realtek PCIe GbE Family Controller and virtual networking adapters. The inventory exposed no Wi-Fi adapter. |
| Bluetooth | No Bluetooth adapter appeared in present PnP entries. `bthserv` was stopped. |
| WLAN driver query | `netsh wlan show drivers` returned that WLAN AutoConfig (`wlansvc`) was stopped. The inventory did not change its state. |
| Android handset | No Android, USB debugging or portable device entry appeared in the present-device inventory. Android platform-tools 37.0.3 ran `adb devices -l` and listed zero devices. |
| Storage/performance | No representative Surface, removable storage, or wireless throughput run was available. |

The host lacks the detected radio and companion device required to measure direct wireless operation. Software can be built and loopback-tested on this machine. Wireless AP start, handset discovery, cross-platform role negotiation, IP assignment, throughput and cellular behavior all remain **unverified**.

## Capability requirements

| Component | Requirement to test | Known dependencies |
| --- | --- | --- |
| Windows Desktop | A currently supported Windows build, at or above Windows build 19041, in x64 or ARM64 | The app targets Windows SDK 10.0.19041 and includes its .NET runtime. Microsoft's supported Windows 10 list is limited to servicing editions. For an older Surface, check the exact Windows build, edition, architecture and wireless driver. [Microsoft .NET OS support](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions) |
| Wi-Fi Direct | Both chipsets and drivers support Wi-Fi Direct and both radios are on | Android Wi-Fi Direct hardware support, Windows OEM driver and Windows WLAN service, OS approvals, compatible group ownership and IPv4 provisioning. Band availability depends on both radios and regulatory settings. [Android requirements](https://developer.android.com/develop/connectivity/wifi/wifi-direct) · [Microsoft requirements](https://learn.microsoft.com/en-us/samples/microsoft/windows-universal-samples/wifidirect/) |
| Windows private AP | Windows adapter/driver support for the WinRT Wi-Fi Direct legacy group owner | Windows Mobile Hotspot must be off. Verify the created AP and host interface on the actual driver. The deprecated Hosted Network indicator alone does not establish WinRT legacy AP support. [Microsoft legacy AP sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/WiFiDirectLegacyAP) |
| Android app and local-only AP | Android 10 (API 29) minimum, target SDK 36, user approval for `WifiNetworkSpecifier` | Model, OS and radio decide whether concurrent Wi-Fi associations are possible. Android documentation restricts concurrent local-only associations to supporting devices and qualifying apps. [Android Wi-Fi network specifier](https://developer.android.com/reference/android/net/wifi/WifiNetworkSpecifier) |
| Android Wi-Fi permissions | Grant Nearby devices when requested on Android 13+, and location permission for older devices where required | The system Location setting may also have to be on for Wi-Fi Direct peer or service discovery. Android's future target-level local networking restrictions should be exercised before raising the app target SDK. [Android Wi-Fi permissions](https://developer.android.com/develop/connectivity/wifi/wifi-permissions) · [Android local network permission](https://developer.android.com/privacy-and-security/local-network-permission) |
| Windows and Android BLE | BLE advertiser on Windows, BLE scanner on Android, enabled Bluetooth, and app permissions | Advertisement timing can be affected by other software or driver policy. Android Nearby devices approval is required for Bluetooth scanning on Android 12+ when the app targets API 31+. [Microsoft publisher behavior](https://learn.microsoft.com/en-us/uwp/api/windows.devices.bluetooth.advertisement.bluetoothleadvertisementpublisher) · [Android Bluetooth permissions](https://developer.android.com/develop/connectivity/bluetooth/bt-permissions) |
| Existing LAN | Common network with a route between phone and Windows server | mDNS requires multicast delivery. Manual HTTPS address entry can be used when only multicast is filtered. [Android NSD reference](https://developer.android.com/reference/android/net/nsd/NsdManager) |
| Cellular retention | Phone has an active SIM/eSIM and data service while using the PocketDrive link | Depends on handset, connectivity policies and selected transport. Record the route and whether a separate app can access Internet while a local transfer runs. [Android network routing](https://developer.android.com/reference/android/net/Network) |

## Physical result matrix

| Target | Discovery | Link and IP | Authenticated transfer | Reconnection and resume | Cellular | Evidence |
| --- | --- | --- | --- | --- | --- | --- |
| Native Wi-Fi Direct, Android ↔ Windows | Unverified | Unverified | Unverified | Unverified | Unverified | No compatible radio or handset available on the development host |
| Windows private AP, Android client | Unverified | Unverified | Unverified | Unverified | Unverified | No compatible radio or handset available on the development host |
| Windows Settings Mobile Hotspot without upstream | Unverified | Unverified | Unverified | Unverified | Unverified | No compatible radio available on the development host |
| BLE beacon, Windows → Android | Unverified | Outside beacon scope | Outside beacon scope | Outside beacon scope | Outside beacon scope | No compatible radio or handset available on the development host |
| Existing LAN, Android ↔ Windows | Unverified | Unverified | Unverified | Unverified | Unverified | No attached Android handset |
| Manual HTTPS address, Android ↔ Windows | No discovery step | Unverified | Unverified | Unverified | Unverified | No attached Android handset |

Add a separate row for each tested Windows and Android combination. Record the Windows build, architecture, radio adapter and driver version, Android model and build, Wi-Fi band, cable/upstream state, PocketDrive artifacts, and a reference to reproducible logs or screenshots. See [physical testing procedures](TESTING.md).
