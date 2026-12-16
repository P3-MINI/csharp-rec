# FairPlay Recorder (`p3-rec`)

Cross-platform desktop screen recorder for MINI lab assignments and exams (`.NET 10` NativeAOT + Avalonia UI).

## How It Works

- Launches in a **Ready** state so the student clicks **Start** when ready to begin recording.
- Supports **Pause** (with confirmation dialog; hides the yellow border, stops `ffmpeg`, and freezes elapsed time) and **Resume** (requests a fresh recording segment from the SMS API and continues the cumulative elapsed timer).
- Requests a per-student recording location from `https://sms.mini.pw.edu.pl/create?username=<login>` and validates it against allowed lab share prefixes (`\\nonus\teachers\`, `\\nonus.mini.pw.edu.pl\teachers\`, `/home2/samba/`).
- Captures screen video only (no audio) via `ffmpeg` (`x11grab` on Linux X11, `gdigrab` on Windows) as MPEG-TS piped directly into the network share file.
- Displays a click-through yellow border around every connected screen while recording is active (toggleable from the window, tray menu, or `--no-border`).
- Automatically recovers from transient `ffmpeg`, display-change, or network-share interruptions by opening a new segment.
- Enforces one instance per user session (relaunching focuses the running window).
- On first run, installs the desktop launcher (`fairplay.desktop` on Linux, `FairPlay Recorder.lnk` pointing to `\\nonus\teachers\hermant\public\p3-rec-windows\p3-rec.exe` on Windows) without overwriting existing files.

## Requirements

- **Linux**: X11 / Xorg session (Wayland is not supported by `x11grab`) and `ffmpeg` in `/usr/bin/ffmpeg`, `/usr/local/bin/ffmpeg`, `/bin/ffmpeg`, or alongside `p3-rec`.
- **Windows**: `ffmpeg.exe` in `Program Files\ffmpeg\bin`, alongside `p3-rec.exe`, or in an admin-protected directory (`Program Files` / `System32`) on machine-wide `PATH`.

## CLI Options

```text
p3-rec -h, --help      Show usage and exit
p3-rec -v, --version   Show version and exit
p3-rec --no-border     Disable the yellow screen border while recording
```

In `Debug` builds only, offline UI testing flags are available (zero network requests or real `ffmpeg` processes):

```bash
dotnet run --project p3-rec -- --mock
dotnet run --project p3-rec -- --mock-error
dotnet run --project p3-rec -- --mock-restart
dotnet run --project p3-rec -- --mock-delay
```

## Diagnostics

Sanitized rotating logs (never containing secret recording filenames or paths) are written to a per-user folder in the system temp directory (`%TEMP%\FairPlay\p3-rec.log` on Windows, `${TMPDIR:-/tmp}/fairplay-<user>/p3-rec.log` on Linux). The **Copy Details** button on error screens copies the diagnostic summary and log path for TAs.

## Building & Testing

NativeAOT publishing requires running on the target OS (Linux builds `linux-x64`; Windows builds `win-x64`):

```bash
dotnet test p3-rec.Tests/p3-rec.Tests.csproj -c Release
dotnet publish p3-rec/p3-rec.csproj -c Release -r linux-x64 --self-contained true
dotnet publish p3-rec/p3-rec.csproj -c Release -r win-x64 --self-contained true
```
