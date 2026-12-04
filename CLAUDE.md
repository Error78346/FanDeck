# FanDeck: working notes for Claude

Fan controller on LibreHardwareMonitorLib + PawnIO. Target machine:
MSI B550M PRO-VDH WIFI, Nuvoton NCT6687D (8 fan headers), Ryzen 5 5500, RX 580.
Repo: github.com/Error78346/FanDeck (public).

## Architecture
- `Engine.cs`: control loop + named-pipe server (`FanDeck.v2`, newline-delimited JSON). Hosted by
  `FanService` (Windows service "FanDeck", LocalSystem, auto-start), or `--engine` in the foreground.
- `MainForm.cs`: unelevated WebView2 window + tray; relays page <-> service. Handles `startup`
  (HKCU Run key), `openFolder`, `startService` locally.
- `ui/` (index.html, styles.css, app.js): embedded and inlined at runtime. Meshwerk design theme
  (G:\stuff\Meshwerk\src\styles.css). Layout modelled on Fan Control: Controls / Curves / Sensors / Settings.
- `Config.cs`: profiles → curves (Graph/Flat/Mix) + control assignments; fan names are global.
  Stored in %ProgramData%\FanDeck\config.json; migrates v0.1 per-user config.
- Logo: `assets/logo.svg`; `assets/make-logo.ps1` regenerates `assets/logo.ico`.

## Workflow after every change (user's standing request)
1. `.\build.ps1 -Bump -Install` (or `-Minor -Install` for features): builds the installer into `dist\`,
   then installs it silently and opens FanDeck. The user wants every build auto-installed; the
   installer needs admin, so expect exactly one UAC prompt per install.
   (`dist\`, `publish\`, `bin\`, `obj\` are gitignored).
2. Commit with a clear message, then `git push` to `origin main`.

## Rules
- Apart from the `-Install` step, do NOT launch FanDeck.exe elevated (`--probe`/`--engine`):
  anything elevated pops a UAC prompt on the user's screen. Ask the user to run it instead.
- To check the UI, serve `ui/` with `python -m http.server` and open it in the browser pane:
  app.js falls back to demo data when there's no WebView2 host.
- MSI Center can hold the ISA bus mutex; Super I/O detection is retried at startup.
