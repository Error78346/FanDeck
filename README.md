# FanDeck

Direct fan control for MSI motherboards, without MSI Center.

Built for the MSI B550M PRO-VDH WIFI (Nuvoton NCT6687D Super I/O), but it works with
any board and GPU that [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
can control.

## Features

- One card per fan header (plus GPU fan) with live RPM and duty
- Modes per fan: **BIOS (auto)**, **Fixed speed**, **Curve** (any temperature sensor as the source)
- Drag-to-edit curves: drag points, double-click to add, right-click to remove
- Safety: all managed fans go to 100% at 90 °C CPU or if a curve's sensor stops reading;
  ramp limiting to stop pulsing; fans are handed back to the BIOS on exit or crash
- Lives in the tray; optional elevated start at sign-in (no UAC prompt each login)
- Settings in `%APPDATA%\FanDeck\config.json`

## Requirements

- Windows 10/11 x64
- [PawnIO](https://pawnio.eu/) driver: `winget install namazso.PawnIO` (the installer offers this)
- Uninstall or stop MSI Center: its services fight over the same fan registers

## Build

Needs the .NET 8 SDK and Inno Setup 6 or 7.

```powershell
.\build.ps1          # app in publish\, installer in dist\
.\build.ps1 -Bump    # bump the patch version first
```

`FanDeck.exe --probe <file>` writes a read-only report of detected fans and sensors.
