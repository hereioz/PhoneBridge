# PhoneBridge

Link an iPhone to a Windows PC over Wi-Fi. No app on the iPhone: it uses Safari, the Shortcuts app and
AirPlay, which every iPhone already has.

- **Files:** send photos and files from the iPhone to the PC, and drop files on the PC to save them on the iPhone.
- **Text & clipboard:** text sent from the iPhone lands on the PC clipboard; text from the PC shows up on the iPhone.
- **Screen mirroring:** mirror the iPhone screen to the PC with Control Center › Screen Mirroring
  (via the free [uxplay-windows](https://github.com/leapbtw/uxplay-windows) AirPlay receiver).
- **Webcam:** use the iPhone camera as **PhoneBridge Camera** in Zoom, Teams, Discord, OBS and the Camera app.
- **Shortcuts (optional):** one-tap iPhone Shortcuts to send your newest photo, copy text to the PC,
  or paste the PC's clipboard on the iPhone (great with Back Tap).
- Installable as a Home Screen web app, lives in the tray, Windows 11 look with light/dark mode.

## Install

Download **PhoneBridge-Setup.exe** from [Releases](https://github.com/hereioz/PhoneBridge/releases/latest) and run it. You'll see one admin prompt, and it installs:

- PhoneBridge (no .NET install needed)
- the PhoneBridge Camera webcam (Windows 11)
- [uxplay-windows](https://github.com/leapbtw/uxplay-windows) for screen mirroring, downloaded from its official release and checked by SHA-256
- a firewall rule so the iPhone can connect on private (home) networks, and optionally a start-with-Windows entry that keeps it in the tray

Open PhoneBridge, scan the QR code with the iPhone camera, and follow the page. The iPhone and PC must be on the same network.
Windows SmartScreen may warn about an unknown publisher because the installer isn't code-signed. Choose **More info › Run anyway**.

## Build

Needs the .NET 9 SDK, Visual Studio 2022 C++ Build Tools (for the webcam) and [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for the installer).

```powershell
# 1. The webcam component (native C++)
Native\PhoneBridgeCam\build.cmd

# 2. The installer (publishes the app, then builds Installer\out\PhoneBridge-Setup-<version>.exe)
Installer\build.ps1 -Version 1.0.1
```

`PhoneBridge.exe --background` starts it in the tray; `PhoneBridge.exe --quit` closes a running copy.

## How it works

| Part | What it does |
|---|---|
| `App.xaml.cs`, `MainWindow.*`, `TrayIcon.cs` | WPF app with the Fluent (Windows 11) theme; closes to the tray |
| `Services/BridgeServer.cs` | Kestrel web server the iPhone talks to (HTTP on 47820, HTTPS on 47821 for the camera) |
| `Services/BridgeState.cs` | Shared files, texts, pairing key; the window and server both use it |
| `Services/CameraService.cs` | Latest camera frame; readers always skip to the newest so nothing lags |
| `Services/CertificateService.cs` | PhoneBridge's own small certificate authority, so Safari allows the camera over HTTPS |
| `Services/MirrorService.cs` | Starts/stops and tunes the AirPlay receiver for the PC's hardware |
| `Services/WebcamService.cs` | Installs and starts the virtual webcam |
| `Native/PhoneBridgeCam` | C++ Media Foundation source loaded by Windows' camera service (Frame Server) |
| `Web/phone.html`, `Web/camera.html` | The iPhone pages (embedded into the .exe) |
| `Installer/PhoneBridge.iss` | Inno Setup installer: app, webcam, uxplay-windows download, firewall rule |

## Security

- Pairing uses a random key shown only in the PC's QR code; **New code** in the app revokes every paired phone and Shortcut.
- The webcam's frame feed only answers requests from the PC itself (loopback).
- Each PC creates its own certificate authority; its private key stays in `%APPDATA%\PhoneBridge` and is never shared.
- Built for a trusted home network; traffic other than the camera page is plain HTTP on the LAN.
