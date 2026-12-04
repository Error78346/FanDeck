# FanDeck: working notes for Claude

WinForms (.NET 8) fan controller on LibreHardwareMonitorLib + PawnIO. Target machine:
MSI B550M PRO-VDH WIFI, Nuvoton NCT6687D (8 fan headers), Ryzen 5 5500, RX 580.

## Workflow after every change (user's standing request)

1. `.\build.ps1 -Bump` to bump the patch version and build the installer into `dist\`
   (`dist\`, `publish\`, `bin\`, `obj\` are gitignored).
2. Commit with a clear message, then `git push` to `origin main`.

## Rules

- Do NOT launch FanDeck.exe (including `--probe`): it requires admin and pops a UAC
  prompt on the user's screen every time. Ask the user to run it instead.
- MSI Center can hold the ISA bus mutex; Super I/O detection is retried at startup.
