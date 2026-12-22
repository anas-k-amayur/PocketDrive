# PocketDrive workspace

- Implement phases in the order shown in `docs/DEVELOPMENT_ROADMAP.md`.
- Keep connectivity separate from authenticated transport and transfer state. Preserve operating system consent and permissions.
- Use temporary directories and synthetic fixtures in tests. Keep development keys, credentials, device identifiers and backup files out of source control and logs.
- Record builds and automated tests independently from radio tests. Phase 0 requires physical Windows and Android devices before it can pass.
- Update the documented wire contract alongside endpoint changes and run the Phase 0 automated suite after touching it.
