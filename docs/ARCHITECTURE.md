# Architecture

| Component | Responsibility |
| --- | --- |
| Android gallery | Queries accessible MediaStore photos and videos, renders bounded thumbnails and opens local viewers without waiting for the server. |
| Android connection | Reads QR codes, verifies the Windows certificate and server identity, keeps bearer credentials encrypted by Android Keystore and retries saved addresses. |
| Android backup | Maintains SQLite metadata by server and destination, reconciles manifests, resumes upload queues and schedules optional WorkManager runs. |
| Windows desktop | Starts the server, displays the QR and network status, selects the backup destination and manages the tray and power state. |
| Windows server | Authenticates paired devices, commits durable upload offsets, verifies completed content and exposes device-scoped media and manifests. |
| Windows storage | Resolves the selected Windows volume and folder, stores ordinary media files and tracks revisions in durable records on the PC. |

The network association is configured in the operating system. The Windows listener accepts local IPv4, including reachable private hotspot connections. Gallery queries and thumbnails run independently of the connection and backup work.
