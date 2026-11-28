# Obtainium-PC 2.1

Fixes for the Apps page layout, reported after 2.0.

## Changed
- **The Apps page is a single list by default.** Apps are listed one below another, and clicking an app opens its page.
- **Optional side pane.** A layout button next to Select on the Apps page, and a "Show a side pane" switch in Settings, split the view into the list and the details side by side. It is off by default and only shows when the window is wide enough.

## Fixes
- The Select button is no longer cut off in the split view.
- The details pane no longer flickers in and out while the window is near the width where the split view starts.
- The window layout is no longer recomputed and re-navigated on every resize step, which was the suspected cause of a crash when resizing the window. The app was resized across 18 window sizes, with rapid continuous resizing in both layouts, on a Windows runner without a crash.

## Downloads
- Obtainium-PC-v2.1-win-x64-Setup.exe: installer, with an optional desktop shortcut. Needs administrator permission.
- Obtainium-PC-v2.1-win-x64-portable.zip: unzip anywhere and run ObtainiumPC.exe.
- SHA256SUMS.txt: checksums of both files.

Requires Windows 10 1809 or newer, 64-bit.

## Feedback
Please report problems at https://github.com/Star-Dust-0/Obtainium-PC/issues.
