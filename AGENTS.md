# PocketDrive workspace

- Implement the QR and gallery migration in the order shown in `docs/DEVELOPMENT_ROADMAP.md`.
- Keep operating system network setup, pinned HTTPS authentication, local gallery access and transfer state separate. Preserve media permissions and Android deletion consent.
- Count only verified server copies as backed up. Preserve cached metadata across disconnects and distinguish a missing file from an unavailable backup destination.
- Use temporary directories and synthetic fixtures in tests. Keep development keys, credentials, device identifiers and backup files out of source control and logs.
- Record builds and automated tests independently from radio tests. Phase 0 requires physical Windows and Android devices before it can pass.
- Update the documented wire contract alongside endpoint changes and run the Phase 0 automated suite after touching it.
