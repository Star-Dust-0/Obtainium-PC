<div align="center">

<img src="assets/graphics/icon-512x512.png" width="96" alt="Obtainium-PC icon">

# Obtainium-PC

**Get Windows app updates straight from the source.**

![Platform](https://img.shields.io/badge/platform-Windows%2010%201809%2B%20x64-blue)
![Version](https://img.shields.io/badge/version-2.2.1-orange)
![License](https://img.shields.io/badge/license-GPL--3.0-green)

[Download](https://github.com/Star-Dust-0/Obtainium-PC/releases/latest) · [Features](#features) · [Screenshots](#screenshots) · [Install](#download-and-install)

</div>

Obtainium-PC tracks Windows apps by their release pages, tells you when a new version is out, and downloads it, all from one native Windows app. It is the Windows counterpart of Obtainium for Android, built with WinUI 3.

## Features

| Feature | What it does |
| --- | --- |
| **Add by URL** | Paste a release page link; the app finds the latest release and the Windows files in it. |
| **Track-only mode** | Follow an app's releases without installing anything through the program. |
| **Windows-only tracking** | Android store sources and APK-only releases are refused when adding, and Android records in an import are skipped with a note. Nothing already saved is deleted. |
| **Update health** | See which apps are current, outdated, unchecked or failing, and ignore or restore individual apps. |
| **Minimum update age** | Enforced when an update is applied. |
| **Download retries** | Automatic retries on timeouts, network errors, 429 and 5xx. |
| **Categories** | Group apps, and switch on "Skip update checks" for a whole category. |
| **Background check guards** | "Don't check on a metered connection" and "Don't check on battery power", both off by default and affecting background checks only. |
| **Download size** | The detail page shows the size of the selected file when it is known. |
| **Import and export** | Export your app list, optionally after every change, and import it back with existing records kept as they are. |
| **Look and language** | Light and dark themes, many languages including right-to-left, filter and sort, and `obtainium://` deep links. |
| **Visible installers** | Installers run visibly. Nothing is installed silently. |

Supported sources: GitHub, GitLab, Forgejo (including Codeberg), SourceForge, SourceHut, itch.io, Jenkins, any HTML page, and direct file links.

## Screenshots

<div align="center">

<img src="windows/docs/screenshots/user-apps.jpg" alt="Apps list with the app detail pane" width="760"><br><br>
<img src="windows/docs/screenshots/02-add.png" alt="Add App page" width="760"><br><br>
<img src="windows/docs/screenshots/03-health.png" alt="Update Health page" width="760">

</div>

## Download and install

The current version is **2.2.1**. Both files are on the [latest release](https://github.com/Star-Dust-0/Obtainium-PC/releases/latest):

| File | Use it when |
| --- | --- |
| `Obtainium-PC-v2.2.1-win-x64-Setup.exe` | You want the normal installer. It installs to `C:\Program Files\Obtainium-PC` and asks for administrator permission. |
| `Obtainium-PC-v2.2.1-win-x64-portable.zip` | You want to unzip anywhere and run `ObtainiumPC.exe`. |

## Requirements

- Windows 10 1809 or newer, 64-bit.
- The app is not code-signed, so Windows SmartScreen may warn on first run.
- The metered and battery checks use Windows' own state and were not tested on a real laptop.

## Project structure

```
Obtainium-PC/
├── windows/
│   ├── ObtainiumPC/              the app
│   │   ├── Pages/                Apps, Add App, App Detail, Settings, Logs, Import/Export
│   │   ├── Services/             update checks, downloads, installs, storage
│   │   ├── Sources/              GitHub, GitLab, Forgejo, HTML and direct-link sources
│   │   ├── Models/               tracked app and settings records
│   │   └── Assets/               app icon and logo
│   ├── ObtainiumPC.Tests/        unit tests
│   ├── docs/screenshots/         the screenshots above
│   ├── packaging/                installer and portable packaging
│   └── tools/                    helper scripts
├── assets/
│   ├── graphics/                 icon used by this README
│   ├── translations/             translation source files
│   └── ca-certs/                 certificates used for download checks
├── .github/workflows/            build, test and release pipelines
├── .dockur-test/                 the real Windows 11 VM test
└── global.json                   .NET SDK version
```

## Branches and releases

`main` is the only branch, and every change lands on it. Releases are cut from `main` as signed installers and portable archives published on the [releases page](https://github.com/Star-Dust-0/Obtainium-PC/releases), and the notes for each one live in `RELEASE_NOTES.md`, not in this file.

## Credit and license

Obtainium-PC is a Windows port of [Obtainium](https://github.com/ImranR98/Obtainium) by ImranR98. All credit for the original idea, design and icon goes to the original author. The translation source files in `assets/translations` come from the original project.

GPL-3.0. See [LICENSE.txt](LICENSE.txt).

<div align="center">

**brought to you by [Instinct](https://instinct.com)**

</div>
