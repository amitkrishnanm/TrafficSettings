# Traffic Settings 2.0

A *Cities: Skylines II* mod (built on top of the **Traffic** mod by krzychu124) that automatically removes unsafe lane connections and U-turns across intersections while preserving custom safe lane overrides, tram/track routes, bike lanes, and building driveway access.

## Features
- **Remove All Unsafe Connections**: Scans city intersections in small frames-paced batches, removing unsafe turns and geometric U-turns while keeping customized safe lane connections and restoring access on driveways/straight segments.
- **Automatic Intersection Monitoring**: Detects newly created junctions, upgraded/replaced roads (even with identical lane counts), and edge topology changes, settling and cleaning unsafe turns automatically.
- **Restore Building & Parking Access**: Clears accidental lane overrides on 2-edge segments and driveways that block vehicles from reaching buildings or parking structures.
- **Clean Customized Intersections**: Option to strip unsafe connections from player-customized intersections without wiping their safe lane setups.

## Building
1. Ensure *Cities: Skylines II* modding toolchain is installed (`CSII_TOOLPATH` user environment variable configured).
2. Run:
   ```powershell
   dotnet build TrafficSettings.csproj -c Release
   ```
   `TrafficSettings.Core` builds into `bin/Core/<Configuration>/TrafficSettings.Core.dll` and is embedded as a resource inside `TrafficSettings.dll`.

## License
This project is **All Rights Reserved** (free for players & monetized gameplay videos/livestreams and GitHub contributions; no reselling, paywalling, redistribution, or patent grant). See [LICENSE.md](LICENSE.md) for details.
