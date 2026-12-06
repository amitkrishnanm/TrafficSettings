# Traffic Settings 2.0

[![Cities: Skylines II](https://img.shields.io/badge/Cities:%20Skylines%20II-Mod-orange.svg)](https://www.paradoxinteractive.com/games/cities-skylines-ii)
[![Version](https://img.shields.io/badge/Version-2.0.0-green.svg)](https://github.com/amitkrishnanm/TrafficSettings)
[![Dependency: Traffic](https://img.shields.io/badge/Requires-Traffic%20Mod%20(80095)-blue.svg)](https://mods.paradoxplaza.com/mods/80095/Windows)
[![License: All Rights Reserved](https://img.shields.io/badge/License-All%20Rights%20Reserved-red.svg)](LICENSE.md)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-kl09joker-yellow.svg)](https://buymeacoffee.com/kl09joker)

**[GitHub Repository](https://github.com/amitkrishnanm/TrafficSettings)** · **[Requires Traffic Mod (80095)](https://mods.paradoxplaza.com/mods/80095/Windows)** · **[Buy Me a Coffee](https://buymeacoffee.com/kl09joker)**

A *Cities: Skylines II* mod (built on top of the **Traffic** mod by krzychu124) that automatically removes unsafe lane connections and geometric U-turns across intersections while preserving custom safe lane overrides, tram/track routes, bike lanes, and building driveway access.

---

## How to Use

1. Ensure the **[Traffic](https://mods.paradoxplaza.com/mods/80095/Windows)** mod (`ModId: 80095`) is installed and enabled.
2. Open **Options → Mod Settings → Traffic Settings 2.0**.
3. Toggle automatic monitoring or trigger citywide maintenance actions (**Remove All Unsafe Connections**, **Restore Road Access**, **Log Diagnostic Snapshot**).

---

## Features

- **Remove All Unsafe Connections**: Scans city intersections in small frame-paced batches, removing unsafe turns and geometric U-turns while keeping customized safe lane connections intact and showing live scan progress.
- **Automatic Intersection Monitoring (`RemoveUnsafeOnNewIntersections`)**: Detects newly created junctions, upgraded/replaced roads (even with identical lane counts), and edge topology changes, automatically settling and cleaning unsafe turns.
- **Clean Customized Intersections (`CleanCustomIntersections`)**: Optionally strips unsafe connections from player-customized intersections without wiping valid custom lane setups.
- **Keep Disabled Traffic Lights Off (`PreserveDisabledTrafficLights`)**: Prevents Cities: Skylines II from automatically re-enabling traffic lights you manually removed when adjacent roads are upgraded, split, or reconnected (while still respecting explicit manual re-enables).
- **Restore Building & Parking Access (`RestoreRoadAccess`)**: Clears accidental lane overrides on 2-edge segments and driveways that block vehicles from reaching buildings or parking structures.
- **Diagnostic Snapshot (`LogDiagnosticSnapshot`)**: Writes detailed intersection/lane diagnostic telemetry to the Cities: Skylines II logs for troubleshooting.

---

## Building

1. Ensure the *Cities: Skylines II* modding toolchain is installed (`CSII_TOOLPATH` user environment variable configured).
2. Run:
   ```powershell
   dotnet build TrafficSettings.csproj -c Release
   ```
   `TrafficSettings.Core` compiles into `bin/Core/<Configuration>/TrafficSettings.Core.dll` and is embedded as a resource inside `TrafficSettings.dll`.

---

## License

This project is **All Rights Reserved** (free for players & monetized gameplay videos/livestreams and GitHub contributions; no reselling, paywalling, redistribution, or patent grant). See [LICENSE.md](LICENSE.md) for details.
