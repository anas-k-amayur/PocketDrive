# Phase 0 limitations

- Router-free Android–Windows interoperability, BLE discovery reliability, reconnection and coexistence with cellular data require the physical hardware matrix. Windows driver support and Android model behavior can affect these results.
- The desktop generates a fresh WPA2 passphrase when the test AP starts. Rejoining a restarted AP can require entering its new passphrase and confirming the Android OS prompt. BLE carries a discovery hint. Initial setup still uses manual entry of the certificate fingerprint and pairing code.
- This build uses foreground controls and transfers explicitly selected files. File shares, a backup scheduler, restoration, media previews and local-file deletion are later phases.
- One Windows process owns a dedicated fixed-volume state directory. There is a 16 GiB per-file ceiling, a 128-transfer state-directory ceiling, a 16-device limit and a 256 MiB minimum free-space reserve.
- Windows revocation covers all paired test devices. State directory changes can create a new server identity that requires pairing again.
- The APK uses a debug signature. The portable Windows build carries its .NET runtime. Full production deployment and signing remain tracked in the roadmap.
