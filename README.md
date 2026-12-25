# Aurora Receiver

> [!WARNING]
> **This app was made by AI.** Aurora Receiver was designed and written by an AI (Anthropic's Claude) at the request of the repository owner, who published it.
> It has been tested on real hardware, but it has **not** been reviewed line by line by a professional developer and may still have bugs.
> **Use it at your own risk.** It is provided "as is", without warranty (see [LICENSE](LICENSE)).

Turn your Windows PC into a **Bluetooth speaker** for your phone or tablet. Play music on your iPhone, iPad or Android device and hear it through the PC's speakers or headphones.

![Aurora Receiver settings, dark theme](docs/settings-dark.png)

## Features

- **Receive audio over Bluetooth** (A2DP) from phones and tablets, using Windows' built-in `AudioPlaybackConnection`.
- **Smooth playback**: Aurora plays the stream itself with a small jitter buffer (about 0.2 s, growing up to 0.5 s on a weak link) and inaudible clock-drift correction. Windows' own playback path keeps almost no buffer and crackles when Bluetooth packets arrive late. You can turn this off in Settings.
- **Several devices at once**, mixed together.
- **Runs in the background**: closing the window hides it to the tray; the tray panel has volume and quick toggles.
- **Auto-connect** remembered devices at start, and reconnect on its own after a device drops.
- **Light and dark themes**, or follow Windows.
- **Light on the hardware**: no polling while idle, about 0.5% of one CPU core while playing, a few MB of memory in the tray.

**Phone calls:** Windows only lets Microsoft's Phone Link handle Bluetooth calls (HFP), so Aurora can't take calls itself. It links to Phone Link, which works alongside it: music through Aurora, calls through Phone Link.

## Download

Get the latest version from [**Releases**](https://github.com/aeVLIX/AuroraReceiver/releases):

| File | What it is |
|---|---|
| `AuroraReceiver-x.y.z-Setup.exe` | Installer. Installs for your user only (no admin rights), adds a Start menu entry, optional start with Windows, and a clean uninstaller. |
| `AuroraReceiver-x.y.z-Portable-win-x64.zip` | Portable. Unzip anywhere and run `AuroraReceiver.exe`. Nothing is installed. |

Both include everything they need; you don't have to install .NET.
Settings are stored in `%LOCALAPPDATA%\AuroraReceiver` (for both versions).

**Requirements:** Windows 10 version 2004 (build 19041) or later, or Windows 11, x64, with Bluetooth.

Windows SmartScreen may warn about the download because it isn't code-signed. Choose **More info → Run anyway** if you trust it.

## How to use

1. Pair your phone with the PC once in Windows **Settings → Bluetooth & devices**.
2. Open Aurora Receiver and press **Connect** next to your phone, or pick the PC as the audio output on the phone.
3. Play music. Aurora remembers the device and connects it automatically next time.

**Tips for clean sound:** Bluetooth and 2.4 GHz Wi-Fi share the same radio band. If you still hear clicks, connect the phone (and ideally the PC) to your router's **5 GHz** Wi-Fi, or turn the phone's Wi-Fi off while listening.

## Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) and, for the installer, [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
# run the app
dotnet run --project src/AuroraReceiver

# build both release packages into .\dist
./build.ps1
```

Project layout:

- `src/AuroraReceiver/`: the WPF app (.NET 10)
  - `Services/ReceiverService.cs`: device discovery and connections
  - `Services/Audio/StreamPlayer.cs`: smooth playback (jitter buffer and drift control)
- `installer/`: Inno Setup script and the AI notice shown during setup
- `build.ps1`: builds the portable zip and the installer

## License

[MIT](LICENSE). Made by AI (Anthropic's Claude).
