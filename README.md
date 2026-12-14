# Gacha Launcher

Gacha Launcher 1.0 is a Windows x64 app that keeps independently installed official PC launchers together in one window.

[Download version 1.0](https://github.com/lidavi115/Gacha-Launcher/releases/tag/v1.0.0)

Install using Gacha-Launcher-1.0.0-Setup.exe. Setup defaults to C:\Program Files\Gacha Launcher and adds a Start menu shortcut. The .NET runtime is included. This release is unsigned, so Windows may show an unknown publisher.

## Use

Click + and select an installed launcher's executable or shortcut. Check the details and save. Native embedding is the default. Use simulated docking if rendering or input fails. External opens an independent window.

Select a sidebar icon to switch launchers. Drag icons to reorder. The gear edits the selected launcher. The book button opens the manual.

Official launchers handle sign-in, downloads, updates and game starts. Gacha Launcher does not include games or official launcher files. Close normally before upgrading or uninstalling. Saved profiles are kept outside the installation folder.

## Build

Use Windows x64, PowerShell 7.2 or newer and the .NET 10 SDK.

Run `./build.ps1` for the self-contained app. Run `./build-installer.ps1 -Compiler "C:\path\to\ISCC.exe"` with Inno Setup 6.7.4 for the installer.

Desktop tests are optional and interact with windows. Read the scripts before running them. They are not required to build the app.

## Limitations

Compatibility varies by launcher, Windows version, elevation and display scaling. Simulated docking is available as a fallback. Tray restoration supports a limited set of Explorer layouts and menu labels. Version 1.0 was built and used on its developer's computer. A clean second-machine installation and every launcher combination have not been verified.

This is a personal project shared as-is. Updates, support and acceptance of contributions are not guaranteed.

## Source and artwork

No open-source license has been selected for this publication. The rocket artwork was supplied during development and its original source and license have not been established. No claim of original authorship is made for that artwork.
