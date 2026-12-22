# Architecture

The Android activity coordinates the connection and transfer views. Android radio discovery, TLS and chunk transfer remain separate so the same session works with a Wi-Fi Direct group, a local-only access-point connection or a LAN address. Windows isolates WinRT radio work and DNS-SD advertisement from the WPF host and ASP.NET Core server.

| Component | Phase 0 responsibility |
| --- | --- |
| Android app | Wi-Fi and BLE discovery controls, endpoint selection, TLS pin and pairing, Storage Access Framework transfer test |
| Windows desktop | Configure a local IPv4 binding, inspect radio state, display Wi-Fi and pairing details, revoke pairing |
| Windows connectivity | WinRT Direct publisher and connection listener, legacy AP, network advertisement |
| Windows server | Local-only Kestrel TLS, pairing, bearer authentication, per-device transfer ownership, durable transfer state |
| Protocol | API and wire definitions shared by the two clients |
| Windows tests | Real HTTPS loopback exercised with synthetic data in a temporary directory |

Phase 0 persists an identity, hashed device tokens and transfer manifests on a fixed local volume. The manifest format keeps the radio experiment independent of the production database and storage-share schema. External volumes, backup metadata, quotas and browsing begin after the hardware gate.
