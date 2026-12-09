# StylusPad

Use an iPad + Apple Pencil as a pressure-sensitive pen tablet for Windows, like a Wacom Intuos.
The iPad is a blank pad mapped to your monitor. Windows sees a real Windows Ink pen with pressure, tilt and an eraser.

```
iPad (StylusPad app) --UDP over Wi-Fi--> PC (StylusHost.exe) --> Windows Ink pen
```

## 1. PC side

Needs Windows 10 1809+ and the .NET 8 SDK.

```powershell
dotnet build windows/StylusHost -c Release
windows\StylusHost\bin\Release\net8.0-windows10.0.17763.0\StylusHost.exe --demo   # test: draws a thin-to-thick stroke
windows\StylusHost\bin\Release\net8.0-windows10.0.17763.0\StylusHost.exe          # normal mode
```

Options: `--port 4545`, `--monitor N` (the list is printed at startup), `--demo`,
`--no-smooth` (inject samples as they arrive instead of replaying them evenly at 240 Hz),
`--max-buffer M` (most delay smoothing may add, default 15 ms).

While you draw, it shows the pen rate, packets per second, Wi-Fi jitter and the smoothing buffer.

### Latency tips
- Put the PC on Ethernet, or at least 5 GHz Wi-Fi close to the router; keep the iPad on 5 GHz too.
- Disable power saving on the PC's Wi-Fi adapter (Device Manager → adapter → Power Management / Advanced).
- Keep the iPad charging while drawing; Low Power Mode caps the screen (and touch delivery) at 60 Hz.

The first time it runs, Windows Firewall asks about network access: allow it on **Private** networks.
It prints the PC's addresses; type one into the iPad app.

> If the window you're drawing into runs as administrator, StylusHost must run as administrator too (Windows blocks the input otherwise).

## 2. iPad app (built by GitHub Actions)

1. Push this repo to GitHub. The **Build iPad app** workflow runs on every change under `ios/` (or start it by hand from the Actions tab).
2. Download the `StylusPad-ipa` artifact from the run and unzip it to get `StylusPad.ipa`.
3. Install it with [Sideloadly](https://sideloadly.io) on Windows: plug in the iPad, sign in with your Apple ID, drop in the .ipa.
4. On the iPad: Settings → General → VPN & Device Management → trust your Apple ID. Turn on Developer Mode if asked (Settings → Privacy & Security).
5. Open StylusPad, allow **Local Network**, enter the PC's address.

With a free Apple ID the app stops launching after 7 days; reinstall it with Sideloadly to renew.

## Using it

- The outlined rectangle is the active area; it takes the shape of your monitor once connected.
- Only the Pencil draws; fingers and your palm are ignored.
- Double-tap Apple Pencil 2 / Pro to toggle the eraser.
- Hover (cursor moves without drawing) works on iPads with Pencil hover (iPad Pro M2 and later).
- Green dot = connected to StylusHost.

In **Krita**: Settings → Configure Krita → Tablet settings → choose **Windows 8+ Pointer Input (Windows Ink)**.
In **Photoshop**: Windows Ink is used by default.

## Wire protocol

Documented at the top of `windows/StylusHost/UdpReceiver.cs`; the iPad side is `ios/StylusPad/PenSender.swift`.
