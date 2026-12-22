# Phase 0 testing

## Automated tests

Run from the repository root on Windows with the .NET 10 SDK.

```powershell
dotnet run --project .\windows\PocketDrive.Tests -c Release
dotnet run --project .\windows\PocketDrive.Tests -c Release -- --large
Push-Location .\android
.\gradlew.bat :app:testDebugUnitTest :app:lintDebug
Pop-Location
```

The Windows tests run a real local Kestrel server in a temporary directory. Assertions cover certificate identity, pairing, authorization, test messages, upload recovery after server restart, verified and ranged download, checksum rejection, cancellation, and revocation. The default run also checks 5 GiB declared-size handling. `--large` streams 4 GiB + 1 MiB in both directions, checks SHA-256, and verifies a Range response starting at 4 GiB. Reserve at least 5 GiB free on the Windows temporary drive for that run. The Android JVM tests exercise the client HTTPS and request behavior with a local test server. See the [compatibility report](COMPATIBILITY.md) for the physical result matrix.

The Windows integration suite and five Android JVM tests passed on the development machine. In a separate loopback smoke test, the Android Kotlin HTTP client ran on a JVM and used the fingerprint and pairing code read from the packaged x64 desktop UI. It rejected an incorrect certificate pin and passed pairing, echo, chunk upload, Range download and SHA-256 verification against the real server.

The extended Windows loopback suite uploaded and downloaded 4 GiB + 1 MiB, matched the SHA-256 digest and returned the correct bytes from a Range request starting at 4 GiB. The same run passed recovery of a partially committed upload after restarting the server.

Windows DNS-SD registration and deregistration succeeded on the local Ethernet interface. The Android debug APK signature verified and unsigned release APK and bundle builds succeeded. Android lint reported zero errors and 14 warnings covering tooling and dependency versions, API-sensitive manifest attributes, hardcoded English labels and the explicit certificate pin. The Windows ARM64 build is cross-published and requires a physical ARM64 launch test.

One idle x64 desktop sample on the [development host](COMPATIBILITY.md) averaged 169 MiB working set, 114 MiB private bytes and 3% of one CPU core over 21 seconds. The loopback listener became reachable after 6.7 seconds. The desktop listener had no clients during idle measurement, while a separate large transfer test was running on the same PC. Surface measurements and wireless throughput remain pending.

## Prepare a Windows device and Android handset

Use the published Phase 0 artifacts or run the [Phase 0 build instructions](BUILD.md). Run commands from the repository root with Android SDK Platform-Tools on PATH. Connect the phone by USB, enable Developer options and USB debugging, and approve the Windows host on the phone. Use USB for APK installation, fixture setup, and evidence capture. Keep USB tethering and ADB forwarding disabled throughout the trial.

```powershell
$PocketDriveExe = (Resolve-Path '.\artifacts\phase0\PocketDrive.Desktop-win-x64\PocketDrive.Desktop.exe').Path
$PocketDriveApk = (Resolve-Path '.\artifacts\phase0\PocketDrive-Phase0-debug.apk').Path
$PocketDriveRun = Join-Path ([IO.Path]::GetTempPath()) ('PocketDrive-hardware-' + [guid]::NewGuid().ToString('N'))
$PocketDriveState = Join-Path $PocketDriveRun 'state'
New-Item -ItemType Directory -Path $PocketDriveState -Force | Out-Null

adb version
adb devices -l
adb install -r $PocketDriveApk
adb shell am start -n com.pocketdrive.mobile/.MainActivity
Start-Process -FilePath $PocketDriveExe -ArgumentList "--data `"$PocketDriveState`""
```

If ADB lists more than one device, use `adb -s <serial>` for every handset command. Before any connection trial, collect versions and radio information. Use `Get-NetAdapter` and IPv4 information again after the direct or AP link appears.

```powershell
Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber, OSArchitecture
Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer, Model
Get-NetAdapter -IncludeHidden | Select-Object Name, InterfaceDescription, Status, DriverVersion
Get-PnpDevice -PresentOnly -Class Bluetooth,Net | Select-Object Status, Class, FriendlyName
netsh wlan show drivers
Get-NetIPAddress -AddressFamily IPv4 | Select-Object InterfaceAlias, IPAddress, PrefixLength, AddressState
adb shell getprop ro.product.model
adb shell getprop ro.build.version.release
adb shell getprop ro.build.version.sdk
adb shell getprop ro.build.fingerprint
```

For Windows firewall diagnostics, first check the listener IPv4 and interface in the desktop and confirm the phone has an address on the same segment. If the listener is reachable only after an inbound rule, run the following in an elevated PowerShell on the test device. Use the same executable path assigned above and the actual address, interface alias, and port from the app. The example wraps the test in a uniquely named rule you can remove afterward. Keep Windows Firewall on. [Microsoft Windows Firewall rule parameters](https://learn.microsoft.com/powershell/module/netsecurity/new-netfirewallrule)

```powershell
$PocketDriveExe = (Resolve-Path '.\artifacts\phase0\PocketDrive.Desktop-win-x64\PocketDrive.Desktop.exe').Path
$PocketDriveListen = Read-Host 'Enter the PocketDrive listener IPv4'
$PocketDriveIf = (Get-NetIPAddress -AddressFamily IPv4 -IPAddress $PocketDriveListen).InterfaceAlias
$PocketDrivePort = [int](Read-Host 'Enter the PocketDrive listener port')
$PocketDriveRule = 'PocketDrive-Phase0-' + [guid]::NewGuid().ToString('N')
New-NetFirewallRule -Name $PocketDriveRule -DisplayName $PocketDriveRule -Direction Inbound -Action Allow `
    -Program $PocketDriveExe -Protocol TCP -LocalPort $PocketDrivePort -LocalAddress $PocketDriveListen `
    -InterfaceAlias $PocketDriveIf -RemoteAddress LocalSubnet

# Run the physical test, then remove its rule in this session.
Remove-NetFirewallRule -Name $PocketDriveRule
```

## Prepare synthetic fixtures

Create the test state on a fixed local Windows drive with space for the payload, transfer staging, and the eventual download copy. For the 5 GiB run, use a filesystem that can store a file larger than 4 GiB and allow space for the source, verified staging file, and exported result on the handset. Change the size to `1KB`, `100MB`, `1GB`, or `(5GB + 1)` and use a new name for each run. This fixture uses deterministic synthetic bytes.

```powershell
$PocketDriveSize = 100MB
$PocketDriveFile = Join-Path $PocketDriveRun "phase0-$PocketDriveSize.bin"
$PocketDriveRandom = [Random]::new(7801)
$PocketDriveBuffer = [byte[]]::new(1MB)
$PocketDriveStream = [IO.File]::Create($PocketDriveFile)
try {
    $PocketDriveRemaining = [long]$PocketDriveSize
    while ($PocketDriveRemaining -gt 0) {
        $PocketDriveRandom.NextBytes($PocketDriveBuffer)
        $PocketDriveCount = [int][Math]::Min([long]$PocketDriveBuffer.Length, $PocketDriveRemaining)
        $PocketDriveStream.Write($PocketDriveBuffer, 0, $PocketDriveCount)
        $PocketDriveRemaining -= $PocketDriveCount
    }
} finally {
    $PocketDriveStream.Dispose()
}
$PocketDriveExpected = (Get-FileHash -LiteralPath $PocketDriveFile -Algorithm SHA256).Hash
adb push $PocketDriveFile /sdcard/Download/
```

## A. Native Wi-Fi Direct, router off

1. Turn off the external router or disable both devices' associations with it and any other access point. Disconnect the Windows Ethernet cable or its test upstream. Turn off Windows Mobile Hotspot and Android hotspot. Leave Wi-Fi radios on and disable mobile data for this offline test.
2. Start the Windows server and select **Start Wi-Fi Direct**. On Android choose **Find Wi-Fi Direct peers** and select the Windows device. Accept any OS-approved pairing prompts; record which prompts appeared, where, and whether either side timed out.
3. Record the Android peer result, whether a group formed, the group owner, and the Windows address and prefix reported by the desktop or network diagnostics. If Android is the group owner and the Windows endpoint is unavailable, log that result and continue with method B.
4. Check that Windows listens on the wireless interface address. If the publisher connected but the server stayed on loopback, select the actual wireless IPv4 under **Listen address** and click **Apply server address**. Use the endpoint shown by the desktop.
5. Complete **Application and transfer checks** below. Record the topology and outcome for this route even if it fails in the discovery or link stages.

## B. Windows private access point, router off

1. Keep the router, Windows upstream and Android mobile data off. Click **Stop wireless** on Windows and **Disconnect wireless link** on Android to end the previous trial. Leave Windows Mobile Hotspot off.
2. Select **Start private AP** on Windows. Record the app's publisher status and Windows listener address. On Android enter the Windows-generated **Network name** and **Wi-Fi passphrase** and select **Join private access point**. Approve the Android network request.
3. Record provisioning, the actual IP endpoint and Android's network status. Confirm the listener IPv4 is the one used on the AP. Try **Find local network servers** while on the AP and record whether the Windows service appears. If Android cannot find the service or fill the address, look up the new direct interface IPv4 on Windows, bind the desktop listener to it, and enter the desktop HTTPS address on Android.
4. Complete the application and transfer checks. Repeat after disconnecting from the AP and after an Android app restart. Record whether Android prompts again. Restarting the Windows AP publisher generates a new passphrase. Capture that separately from resuming an existing AP session.

To evaluate **Windows Settings Mobile Hotspot** separately, stop the PocketDrive publisher. With the Windows upstream disconnected, open **Settings → Network & internet → Mobile hotspot** and record whether a source is shown, whether Windows enables the toggle, and whether a handset gets an address and reaches the listener. Mark a failed toggle, a visible SSID without provisioning, and a working link as distinct outcomes.

## C. BLE and D. local network

- **BLE**. Enable Bluetooth on both devices. Click **Start BLE beacon** on Windows, choose **Find nearby Bluetooth devices** on Android and approve scanning. Compare the visible beacon ID with the desktop. Repeat with Bluetooth off to check status and recovery. The beacon is a presence test. Run Wi-Fi association and HTTPS separately.
- **Existing network**. Put both devices on the same Wi-Fi or Android hotspot with a permitted local route. Start Windows on its address for that segment. On Android choose **Find local network servers**, select the discovered server, and complete the application and transfer checks. Repeat by typing the desktop's HTTPS address manually. If discovery fails, record manual TLS reachability separately.

## Application and transfer checks

1. On Windows, generate a **New pairing code**. On Android, confirm **Server address** is the selected Windows endpoint, enter the desktop's **Certificate SHA-256** and **Pairing code**, and select **Pair**. Run **Check connection** and **Send test message**. Record a returned message and the listener address. Use a separate unpaired client test for a wrong certificate fingerprint or expired code.
2. Choose the fixture with **Choose test file**. Press **Upload / resume**. Record the transfer ID, byte count, and reported checksum. Windows saves the completed file directly in the test state directory under the transfer GUID without hyphens plus `.bin`. Compare that copy with the original fixture.

   ```powershell
   $PocketDriveTransferId = [guid](Read-Host 'Enter the completed transfer ID from PocketDrive')
   $PocketDriveWindowsCopy = Join-Path $PocketDriveState ($PocketDriveTransferId.ToString('N') + '.bin')
   if ((Get-FileHash -LiteralPath $PocketDriveWindowsCopy -Algorithm SHA256).Hash -ne $PocketDriveExpected) {
       throw 'PocketDrive Windows copy checksum mismatch'
   }
   ```

3. Press **Download transfer**, then select **Save verified download** and save it as `pocketdrive-roundtrip.bin` in Android Downloads. Confirm the app accepts the downloaded bytes. Independently compare the downloaded file and source.

```powershell
$PocketDriveRoundtrip = Join-Path $PocketDriveRun 'pocketdrive-roundtrip.bin'
adb pull /sdcard/Download/pocketdrive-roundtrip.bin $PocketDriveRoundtrip
$PocketDriveActual = (Get-FileHash -LiteralPath $PocketDriveRoundtrip -Algorithm SHA256).Hash
if ($PocketDriveActual -ne $PocketDriveExpected) { throw 'PocketDrive round-trip checksum mismatch' }
```

4. Run a new 1 GiB or larger upload. Once some chunks have committed but while it is still active, disable Android Wi-Fi from Quick Settings. Record the interruption and the last committed offset shown, if available. Re-enable Wi-Fi, reconnect to the same Windows server without re-pairing where permitted, and select **Upload / resume**. Verify the existing transfer ID and continuation from a nonzero server offset before comparing the completed hashes. A successful restart from zero does not satisfy resume.
5. Repeat the interrupted run after relaunching Android with the commands below and after closing and reopening Windows Desktop with its original launch command and `--data` directory. Retain each result separately.

   ```powershell
   adb shell am force-stop com.pocketdrive.mobile
   adb shell am start -n com.pocketdrive.mobile/.MainActivity
   ```

6. Use **Download transfer** for a completed large upload that the phone has not yet downloaded. Disconnect Wi-Fi during the download, restore the same PocketDrive link and invoke **Download transfer** again. Check that the verified output hash matches the source and that the download resumes at the last saved byte.
7. Run the router-free offline trial with cell data off first. Then enable only the phone's cellular data, choose **Check Android default network**, run an ongoing PocketDrive transfer, and try opening a page from an independent app using the cellular connection. Record whether the HTTPS transfer still works and whether the other app reaches the internet. Capture Android route and transport information using `adb shell dumpsys connectivity`; redact any private details before sharing it.

## Evidence to attach

For each physical run, include the topology, app builds, device models, OS versions, drivers, radio band, and whether Wi-Fi or BLE permissions or OS prompts were required. Record discovery time, role, assigned addresses, TLS message exchange, upload/download sizes and SHA-256 digests, interruption offset and resumed transfer ID, reconnection time, and cellular outcome. Make separate notes for incompatibility, failed tests, and unavailable equipment. Keep pairing codes, access tokens, AP passwords, and real personal files out of the report.

The router-free milestone requires a physical Android-to-Windows run while an external Wi-Fi router and platform upstream connection are unavailable. At least one router-free route must pass discovery, secured connection, bidirectional transfer, checksum verification, disconnect/reconnect, and resume. Record the cellular result even when the handset cannot retain it. A TCP loopback run cannot satisfy this milestone.
