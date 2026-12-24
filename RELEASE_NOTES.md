# Obtainium-PC 2.2.1

A hotfix release for six defects found in the 2.2.0 audit: two of them changed what the app
actually did, the other four are resource and responsiveness fixes.

## Fixes
- **Certificate pinning and the RuStore workaround apply again.** The TLS validation callback read
  the host from the request object, but the HTTP handler passes the connection's TLS stream, so the
  host was always empty and no pinned host ever matched. The host now comes from the stream.
- **Switching language reaches every tab.** The four top-level pages are cached so a tab switch does
  not rebuild the window; a cached page kept the language it was built in. A language switch now
  drops the cached pages for its re-navigation and translates the ones still in memory, and it
  clears the split view's detail pane so the pane is rebuilt in the new language.
- **The split view's detail pane stays live.** After leaving for Settings and coming back, the pane
  was no longer subscribed to the download registry or to background checks. It reattaches on
  return, so a running download's progress and a check that finished elsewhere show up again.
- **No certificate or native buffer leak when a download's signature is checked.** Both certificate
  handles are released, and the native string buffer that WinVerifyTrust's file info allocates is
  freed.
- **Logging no longer stalls after a burst.** A full log queue drops its oldest lines, and the
  pending counter never returned to zero, so every later flush waited out its whole timeout. The
  writer tracks a sequence number instead, and a batch reaches the file in one write instead of one
  write per line.
- **App icons load off the UI thread.** The install-path check and the exe icon-resource read that
  ran for every row while the list filled now run in the background.
- **Download I/O no longer captures the UI context**: the stream read and the process waits in the
  download path use `ConfigureAwait(false)`.

## Downloads
- Obtainium-PC-v2.2.1-win-x64-Setup.exe: installer, with an optional desktop shortcut. Needs
  administrator permission.
- Obtainium-PC-v2.2.1-win-x64-portable.zip: unzip anywhere and run ObtainiumPC.exe.
- SHA256SUMS.txt: checksums of both files.

Requires Windows 10 1809 or newer, 64-bit.
