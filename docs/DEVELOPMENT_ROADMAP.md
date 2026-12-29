# Development roadmap

PocketDrive uses a local Android gallery and a Windows backup server over a network joined through operating system settings. The repository started with a Phase 0 connectivity proof of concept. It already provided pinned HTTPS, one-use pairing, per-device credentials, resumable chunks, SHA-256 verification and ranged downloads. The gallery, destination management and backup index are new work.

| Phase | Migration order |
| --- | --- |
| 0 · QR connection | Replace radio negotiation and diagnostic screens with QR pairing and trusted reconnection. Reuse the HTTPS host, authentication, file-transfer and integrity checks. Preserve compatibility for the loopback transfer suite. |
| 1 · Android gallery | Make the offline MediaStore gallery the landing page. Add albums, thumbnails, selection and a viewer. |
| 2 · Backup index | Persist media metadata and status by server and destination, then reconcile against the server's paginated manifest. |
| 3 · Manual backup | Add stable Windows destinations, media organization, upload queues, resume and backup controls. |
| 4 · Automatic backup | Run eligible album backups when the trusted server is reachable, within Android background limits. |
| 5 · Backup library | Add server-only browsing, streaming and verified restore. |
| 6 · Free Up Space | Offer deletion only after fresh server verification and Android consent. |
| 7 · Validation and builds | Run automated regressions, record physical acceptance independently, and publish the Android and Windows builds. |

Phase 0 physical verification remains pending. Closing the phase requires a Windows computer and Android handset, including a router-free QR pairing and transfer run over an operating system hotspot. Record network topology, reconnect, interrupted transfer recovery and checksum verification in the [physical test procedure](TESTING.md). Track build and automated test results separately from physical outcomes.

## Places extension

Places builds on the gallery, backup library and restore stages. [Implementation log](PLACES_IMPLEMENTATION.md) covers renderer, indexing, map UI, package management, synchronization, place lookup, editing and validation milestones. Automated checks do not close Phase 0 or [Places device acceptance](PLACES_TEST_MATRIX.md).
