# p3-rec

Desktop screen recorder for MINI lab assignments.

- Records desktop using `ffmpeg` (MPEG-TS, `x11grab` on Linux, `gdigrab` on Windows).
- Requests the output path from `https://sms.mini.pw.edu.pl/create?username=<login>`.
- Writes to the network share path returned by the server.
