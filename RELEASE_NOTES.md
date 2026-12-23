# Obtainium-PC 2.2

A reliability and capability release: the whole app was taken through a five-phase remediation and upgrade plan, and every phase was verified on Windows before release.

## Performance and stability
- One shared HTTP client instead of one per source: fewer sockets, no allocation storm when the source list is built.
- Downloads, hashing, verification and extraction run off the UI thread, so the window keeps responding while several downloads run.
- The Apps split view no longer leaks its visual tree when apps are switched.
- The 32-bit crash in the window-procedure interop is fixed, and the icon reader no longer reads freed memory (a crash on some installers).
- Logging is queued and non-blocking; the log rotates and keeps the directory it was written for.

## Downloads
- Interrupted downloads resume with HTTP Range requests instead of starting over, and a server that cannot resume is handled.
- A failed or cancelled download can be retried from the Downloads list, and its state is reported honestly (dropped connections keep the partial file).

## Security
- Windows Authenticode signature check on downloaded installers, with a warning when the signer changes between versions.
- The zip-slip, zip-bomb, staging and atomic-write protections now cover every archive format the app unpacks.

## New in 2.2
- **MSIX / AppX packages** appear in the installed-apps listing next to registry programs.
- **Optional silent installs**: Inno Setup, NSIS and MSI installers can install unattended, and MSIX packages install without the App Installer window. Off by default, switchable per app, with custom arguments.
- **Portable apps**: `.zip`, `.tar.gz`/`.tgz` and `.7z` archives extract through the same guarded staging path; an optional Start Menu shortcut, command-line shims added to PATH, a running-process check before an update or removal, and a complete "Uninstall portable app" action.
- **Rollback**: the previous installer kept in the download cache can be installed again from the app page.
- **Smarter asset choice**: arch, installer-vs-portable and scope are scored, and a manual pick is remembered as a pattern for later releases.
- **Persistent ETags** so restarts do not spend the GitHub rate limit.
- **Start with Windows, minimized to the notification area.**
- **Release notes and a Major/Minor/Patch label** in the update dialog before a file is picked.

## Downloads
- Obtainium-PC-v2.2.0-win-x64-Setup.exe: installer, with an optional desktop shortcut. Needs administrator permission.
- Obtainium-PC-v2.2.0-win-x64-portable.zip: unzip anywhere and run ObtainiumPC.exe.
- SHA256SUMS.txt: checksums of both files.

Requires Windows 10 1809 or newer, 64-bit.

