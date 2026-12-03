# p3-rec

Screen recorder for Programming 3 - Advanced (`P3A`) and Programowanie 3 - Zaawansowane (`P3Z`) course assignments.

## Functionality

- Records the desktop using `ffmpeg` (MPEG-TS `.ts` format).
- Cross-platform: supports Windows (`gdigrab`) and Linux (`x11grab`).
- Requests a recording file from `https://pages.mini.pw.edu.pl/~hermant/create_recording.php` and locks permissions on exit via `finalize_recording.php`.
- Saves recordings to the Samba share (`/home2/samba/hermant/recordings` on Linux, `Z:\hermant\recordings` on Windows) using the naming scheme:
  ```
  {COURSE}_{username}_{short-hostname}_{YYYYMMDD}_{HHMMSS}_{rand8}.ts
  ```
  Example: `P3A_batmunkhm_p21817_20261127_191425_f856ef65.ts`

## Usage

```bash
p3-rec P3A
p3-rec P3Z
# or
p3-rec --course P3A
```

Preconfigured launchers are provided for both courses:
- Windows: `fairplay-p3a.bat`, `fairplay-p3z.bat`
- Linux: `fairplay-p3a.desktop`, `fairplay-p3z.desktop`
