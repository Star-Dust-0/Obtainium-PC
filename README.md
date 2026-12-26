<div align="center">

<img src="assets/graphics/icon-512x512.png" alt="Obtainium-PC icon" width="220" height="220">

# Obtainium-PC

**Get Windows app updates straight from the source.**

Track apps by their release pages, get told when a new version is out, and download it, all from one native Windows app.

[![Release](https://img.shields.io/badge/release-latest-orange)](https://github.com/Star-Dust-0/Obtainium-PC/releases/latest)
![Platform](https://img.shields.io/badge/platform-Windows%2010%201809%2B%20x64-blue)
![License](https://img.shields.io/badge/license-GPL--3.0-green)

[**Download**](https://github.com/Star-Dust-0/Obtainium-PC/releases/latest) · [Features](#features) · [Screenshots](#screenshots) · [Known limits](#known-limits)

<br>

<img src="windows/docs/screenshots/user-apps.jpg" alt="Apps list with the app detail pane" width="820">

</div>

## Features

| | Feature | What it does |
|---|---|---|
| ➕ | **Add by URL** | Paste a release page link. The app finds the latest release and the Windows files in it. |
| 👁 | **Track-only mode** | Follow an app's releases without installing anything through the program. |
| 🪟 | **Windows-only tracking** | Android store sources and APK-only releases are refused when adding, and Android records in an import are skipped with a note. Nothing already saved is deleted. |
| 🩺 | **Update health** | See which apps are current, outdated, unchecked or failing. Ignore or restore individual apps. |
| ⏳ | **Minimum update age** | Enforced when an update is applied. |
| 🔁 | **Download retries** | On timeouts, network errors, 429 and 5xx. |
| 🗂 | **Categories** | Group apps, and switch on "Skip update checks" for a whole category. |
| 🔋 | **Background check guards** | "Don't check on a metered connection" and "Don't check on battery power". Both are off by default and affect background checks only. Manual update checks still run. |
| 📦 | **Download size** | The detail page shows the size of the selected file when it is known. |
| 💾 | **Import and export** | Export your app list, with optional automatic export after changes, and import it back. Existing records are kept as they are. |
| 🎨 | **Look and language** | Light and dark themes, many languages including right-to-left, filter and sort, and `obtainium://` deep links. |
| 🛡 | **Visible installers** | Installers run visibly. Nothing is installed silently. |

<details>
<summary><b>Supported sources</b></summary>

<br>

GitHub, GitLab, Forgejo (including Codeberg), SourceForge, SourceHut, itch.io, Jenkins, any HTML page, and direct file links.

</details>

## Screenshots

<img src="windows/docs/screenshots/user-apps.jpg" alt="Apps page" width="820">

<img src="windows/docs/screenshots/user-add-app.jpg" alt="Add App page" width="820">

<details open>
<summary><b>Add App</b></summary>
<br>
<img src="windows/docs/screenshots/02-add.png" alt="Add App" width="820">
</details>

<details>
<summary><b>Update Health</b></summary>
<br>
<img src="windows/docs/screenshots/03-health.png" alt="Update Health" width="820">
</details>

<details>
<summary><b>Import / Export</b></summary>
<br>
<img src="windows/docs/screenshots/04-importexport.png" alt="Import and Export" width="820">
</details>

<details>
<summary><b>Settings</b></summary>
<br>
<img src="windows/docs/screenshots/06-settings.png" alt="Settings" width="820">
</details>

## Install

Download the latest release from the [releases page](https://github.com/Star-Dust-0/Obtainium-PC/releases/latest). The file names carry the version shown there:

| File | Use it when |
|---|---|
| `Obtainium-PC-v<version>-win-x64-Setup.exe` | You want the normal installer. It installs to `C:\Program Files\Obtainium-PC` and asks for administrator permission. |
| `Obtainium-PC-v<version>-win-x64-portable.zip` | You want to unzip anywhere and run `ObtainiumPC.exe`. |

Windows 10 1809 or newer, 64-bit. Not code-signed, so Windows SmartScreen may warn on first run.

## Known limits

<details open>
<summary><b>Read before you rely on it</b></summary>

<br>

- The metered and battery checks use Windows' own state and were not tested on a real laptop.
- Some store-specific error messages are still English only.

</details>

## Credit and license

Obtainium-PC is a Windows port of [Obtainium](https://github.com/ImranR98/Obtainium) by ImranR98. All credit for the original idea, design and icon goes to the original author. This project keeps the original GPL-3.0 license (see [LICENSE.txt](LICENSE.txt)). The translation source files in `assets/translations` come from the original project.

<div align="center">

brought to you by Instinct

</div>
