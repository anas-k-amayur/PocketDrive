# Reconnect a reinstalled phone

Use this if you reinstalled PocketDrive or cleared Android app data and the Windows PC still has the original PocketDrive device and backup history. Update both apps first. For an ordinary network change use **Reconnect** or rescan a normal QR to refresh addresses.

## Use the original device on Windows

1. Connect the phone and PC to the same local Wi-Fi network or hotspot. Connect the backup drives if possible. Finish or pause active transfers.
2. In Windows **Overview**, choose **Reconnect reinstalled phone**. Alternatively open **Devices & Pairing** and use the button on the old device card.
3. Check the profile, folder, item count, last activity and disk folder. Two phones with the same model name may belong to different people. Select the original device, choose **Review access** if shown and confirm. Keep this code private. The scanning phone can browse, back up, restore and request deletion of backups in the chosen folder.
4. In Android **Backup**, choose **Scan QR code**. If you have never paired this installation, **Reinstalled?** also opens the scanner after showing instructions. Check the PC name and choose **Reconnect and check**. A successful scan replaces the previous credential. It keeps the device entry, PC-assigned name, profile, device folder, gallery and existing files. The old installation loses access on its next protected request.
5. Allow access to the photos and videos you want to check. If needed choose **Check original files**. Original media access includes embedded location information. The backup comparison reads the same original bytes used by the backup system. Places indexing and location sharing have separate controls.
6. Let the comparison finish. Android loads the authorized backup history in pages and compares SHA-256 and size for potential matches. On a fresh install, reading the local files can take time. The check itself starts no upload. Review the matched count and backup location status before enabling automatic backup again.

## Troubleshooting

* **Old pairing revoked.** Windows cannot reactivate it. In **Devices & Pairing** select **Existing folder** for the original profile and device folder and choose **Generate separate pairing QR**. Scan that code on an unpaired installation. This creates a new credential for the same history. Selecting **New folder in profile** starts a separate history.
* **Already paired to the wrong new folder.** Use the recovery action on the original active pairing. If only the old folder remains, use **Assign folder** on the current device card and reconnect. Check both folders before making any changes to stored files. Recovery does not move, delete or merge previously created folders or backups. Revoke any obsolete credential separately.
* **Code expired, address changed or connection interrupted.** Try **Reconnect** if the phone already saved the replacement. Otherwise select the original device again and generate a fresh recovery QR. Generating or canceling a code leaves the existing credential usable until successful redemption.
* **Drive disconnected.** Updated PCs provide last known verified records marked offline. Ordinary backups skip those matches. An explicit copy to an available destination can still create a second copy. Reconnect the original drive to check current file availability or restore originals. With older PCs, attach the drives before comparing.
* **Only some files match.** Check media grants, including Android selected-photo access, original file access, the chosen device folder and backup drives. New or changed bytes and missing or deleted copies are eligible for backup. A previous phone-only edit, setting, cached thumbnail or incomplete local queue cannot be reconstructed from a verified media manifest.
* **PC application data also lost.** Recovery needs the original Windows database and server identity. A disk of photos alone cannot recreate a trusted pairing. Keep the disk intact and recover Windows state separately.

The recovery code uses the existing pinned HTTPS session and local QR channel. There is no hardware fingerprint, phone account, third-party authentication or public list of profiles. A copied QR can grant access to its holder. Generate it only with the intended phone present.
