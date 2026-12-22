# Phase 0 pairing

1. Get the Windows IPv4 address, port and full lowercase or uppercase hexadecimal SHA-256 leaf certificate fingerprint directly from the Windows UI. The fingerprint is 64 hexadecimal characters. Android uses the exact pinned leaf as the server identity and checks its validity period.
2. Generate a code in the Windows UI. It is 24 hexadecimal characters, expires after five minutes, replaces any prior code, and can be used once.
3. Submit `POST /api/v1/pairing/verify` as JSON containing `code` and `deviceName` over the pinned connection. A successful response contains a `deviceId` GUID and a 64-character hexadecimal `token`.
4. Send authenticated requests with `Authorization: Bearer <token>`. The desktop can revoke all device credentials in its state directory. A fresh code and a valid server pin are needed to pair again.

Android can reuse a previously trusted fingerprint and token after reconnecting to the same Windows identity at a different address. DNS-SD and BLE data alone confer no trust.
