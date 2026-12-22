# Backup engine

Backup and restore begin in Phase 2. The Phase 0 transfer test exercises durable upload offsets, server-side SHA-256 verification and HTTP Range downloads. It stores standard binary test files and records their sizes and hashes.

The Phase 2 design will index accessible Android sources by device and stable source identifier, compare metadata before hashing changed data, then record verified versions transactionally. Backup deletion and Android local-file deletion require distinct workflows. See the [roadmap](DEVELOPMENT_ROADMAP.md) for scope and dependencies.
