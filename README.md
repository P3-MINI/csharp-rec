# p3-rec (SMS migration branch)

Screen recorder prepared for the new SMS service (`https://sms.mini.pw.edu.pl`).

## Functionality

- Records the desktop using `ffmpeg` (MPEG-TS `.ts`, `yuv420p`, `crf 28`, `zerolatency`).
- Cross-platform: supports Windows (`gdigrab`) and Linux (`x11grab`).
- Calls `GET https://sms.mini.pw.edu.pl/create?username=<login>` (with optional `&course=<course>`) and writes directly to the server-provided `path.linux` / `path.windows` location.
- Hides the recording filename from both the terminal UI and `ffmpeg` process arguments.

## Usage

```bash
p3-rec
# or with an optional course argument:
p3-rec P3A
p3-rec P3Z
```
