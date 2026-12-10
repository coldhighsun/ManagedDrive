# Privacy Policy

**Last updated:** 2026-12-10

ManagedDrive is a free, open-source Windows application that creates RAM disks. It runs entirely on your own computer. This policy explains what data the software handles, where it goes, and what choices you have.

**In short:** ManagedDrive has no accounts, no analytics, no telemetry and no advertising. The author does not operate any server that receives your data. The only network traffic the software itself initiates goes to GitHub (and only for the update and prerequisite-download features described below).

## 1. Data we do not collect

ManagedDrive does **not**:

- collect, transmit or sell personal information;
- send usage statistics, crash reports or telemetry anywhere;
- read, upload or index the files you store on a RAM disk;
- require registration, sign-in or an account;
- include third-party advertising or tracking SDKs.

## 2. Data stored locally on your computer

Everything below stays on your machine. ManagedDrive does not transmit any of it.

| Data | Location | Purpose |
|------|----------|---------|
| Settings (language, theme, style, font, disk profiles, update preferences) | `%APPDATA%\ManagedDrive\settings.json` | Remember your configuration between runs |
| Environment-variable backups | `%APPDATA%\ManagedDrive\env-redirects.json` | Restore variables such as `TEMP`/`TMP` that a disk preset redirected |
| Log files | `%APPDATA%\ManagedDrive\logs\` | Troubleshooting. Daily rolling files, at most 5 kept, each capped at 20 MB. Logs may contain disk names, drive letters, image paths and error messages. |
| Disk images (`.mdr`) | A path you choose | Optional persistence of a RAM disk's contents |
| Snapshots (`.mdrs` index and blob store) | Next to the disk image | Optional point-in-time copies of a disk |
| Downloaded installers | `%LOCALAPPDATA%\ManagedDrive\updates` | Self-update and WinFsp installation; cleaned by the updater |

**Disk contents.** Files on a RAM disk live in your computer's memory. They are written to disk only if you configure an image path (or snapshots) for that disk. Images can be compressed and optionally encrypted with a password you choose (AES-256-GCM). The password is never stored in plain text and never leaves your computer. If you lose it, the data cannot be recovered. Note that snapshot index files (file paths, sizes, hashes) and blob file names are not encrypted, even for an encrypted disk.

**System changes you ask for.** Presets can change per-user environment variables (for example `TEMP`, `TMP`) in the Windows registry under `HKCU\Environment` so that programs use the RAM disk. The previous values are backed up locally and restored when the disk is removed or the app exits.

**Local inter-process communication.** The `mdrive` command-line tool talks to the running app, and the app talks to the optional helper service, through local Windows named pipes. This traffic never leaves your computer.

## 3. Network connections

ManagedDrive itself contacts the network only in these cases:

1. **Update check.** By default the app checks the project's GitHub Releases for a newer version about 5 seconds after startup and then about once a day. This is a request to GitHub's servers; it includes the information any HTTPS request carries (such as your IP address and the app's user-agent). No identifier, license key or system information is added by ManagedDrive. You can turn this off with **Settings → Check for updates automatically**.
2. **Update download.** If you choose to install an update, the installer is downloaded from the project's GitHub Releases page, verified against a SHA-256 checksum, and then started.
3. **WinFsp prerequisite.** If the required WinFsp runtime is missing or outdated and you agree to install it, the MSI is taken from the copy bundled with the portable ZIP or downloaded from the WinFsp releases on GitHub, verified against a pinned SHA-256 hash, and installed with elevation.
4. **Installer (.NET runtime).** The regular installer downloads the .NET Desktop Runtime from Microsoft if it is not already installed. The `-offline` installer bundles it and makes no such request.
5. **Links you click.** Opening the project page, the sponsor page or similar links from the app launches your default browser; the destination site's own privacy policy then applies.

`wingetx.exe`, the optional `winget` wrapper, passes your commands to Windows Package Manager. Network activity from `winget` itself is governed by Microsoft's policies.

## 4. Third parties

- **GitHub** receives the update and download requests described above. See [GitHub's Privacy Statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).
- **Microsoft** may receive requests when the installer fetches the .NET runtime or when you use `winget`.
- **WinFsp** ([winfsp.dev](https://winfsp.dev/)) is bundled as the file-system driver and runs locally; it is not used to send data.

ManagedDrive does not share data with any other third party.

## 5. Your choices and control

- Disable automatic update checks in Settings.
- Delete `%APPDATA%\ManagedDrive` and `%LOCALAPPDATA%\ManagedDrive` to remove all settings, logs and downloaded installers. Delete disk images and snapshots yourself from the locations you chose.
- Uninstalling ManagedDrive restores redirected environment variables on exit; check `HKCU\Environment` if the app was terminated abnormally.
- Because the software is open source, you can review exactly what it does in the [source code](https://github.com/coldhighsun/ManagedDrive).

## 6. Security

Disk images can be encrypted with AES-256-GCM using a key derived from your password (PBKDF2). Downloaded installers are verified with SHA-256 before being run. No method of storage is perfectly secure; keep your own backups of important data, since RAM disk contents are lost on power loss or crash unless saved to an image.

## 7. Children's privacy

ManagedDrive is a general-purpose utility, is not directed at children, and collects no personal information from anyone.

## 8. Changes to this policy

If the software's data practices change (for example, if telemetry were ever added), this document will be updated before the change ships, and the "Last updated" date above will change. The full history is available in the repository's Git log.

## 9. Contact

Questions or concerns about privacy can be raised by opening an issue at <https://github.com/coldhighsun/ManagedDrive/issues>.
