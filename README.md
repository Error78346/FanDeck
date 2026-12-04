<p align="center"><img src="assets/logo.svg" width="96" alt="FanDeck logo"></p>

# FanDeck

Direct fan control for MSI motherboards, without MSI Center.

Built for the MSI B550M PRO-VDH WIFI (Nuvoton NCT6687D Super I/O), but it works with
any board and GPU that [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
can control.

## Features

- **Runs from boot as a Windows service.** Fans are managed before anyone signs in, and there are
  no UAC prompts: the window/tray app runs as a normal user and talks to the service.
- **Controls**: one card per fan header (plus GPU fan) with live RPM and duty. Switch a fan on and
  pick which curve drives it. **Rename fans** so you know what's plugged in where.
- **Curves**: reusable, named speed sources.
  - *Graph*: any temperature sensor → fan %, drag-to-edit points
  - *Flat*: fixed %
  - *Mix*: max / average / min of other curves
- **Profiles**: e.g. Silent / Balanced / Performance, each with its own curves and assignments.
  Create, duplicate, rename, delete; switch from the window or the tray icon.
- **Safety**: all managed fans go to 100% at 90 °C CPU or if a curve's sensor stops reading; ramp
  limiting stops pulsing; stopping the service hands every fan back to the BIOS.

## Requirements

- Windows 10/11 x64
- [PawnIO](https://pawnio.eu/) driver: `winget install namazso.PawnIO` (the installer offers this)
- Uninstall MSI Center: its services fight over the same fan registers

## How it fits together

| Piece | Runs as | Does |
|---|---|---|
| `FanDeck.exe --service` | SYSTEM, auto-start at boot | Owns the hardware, runs the 1 s control loop, serves `\\.\pipe\FanDeck.v2` |
| `FanDeck.exe` | Signed-in user | WebView2 window + tray, relays JSON to the service |

Settings: `%ProgramData%\FanDeck\config.json`.

## Build

Needs the .NET 8 SDK and Inno Setup 6 or 7.

```powershell
.\build.ps1          # app in publish\, installer in dist\
.\build.ps1 -Bump    # bump the patch version first
.\build.ps1 -Minor   # bump the minor version first
```

Debugging (elevated prompt): `FanDeck.exe --engine` runs the service logic in the foreground;
`FanDeck.exe --probe <file>` writes a read-only report of detected fans and sensors.

The UI in `ui/` also runs in a plain browser with demo data (`python -m http.server -d ui`).
