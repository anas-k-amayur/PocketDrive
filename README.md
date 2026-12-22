# PocketDrive

PocketDrive is a personal wireless storage and backup project for Android and Windows. The current Phase 0 build tests local connectivity, secure device pairing and resumable test-file transfer. Router-free operation remains pending a physical Windows and Android test.

Use the [hardware test procedure](docs/TESTING.md) to run the desktop and Android apps together. Test files are kept in a private Windows state directory selected for the run. Use the desktop's displayed TLS fingerprint for the first connection and generate a one-time pairing code after checking that the phone is yours.

## Development

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Phase0.ps1
```

See the [build prerequisites](docs/BUILD.md), [connectivity paths](docs/CONNECTIVITY.md), [compatibility inventory](docs/COMPATIBILITY.md), [security model](docs/SECURITY.md) and [development roadmap](docs/DEVELOPMENT_ROADMAP.md). The [known limitations](docs/KNOWN_LIMITATIONS.md) describe what the proof of concept covers.
