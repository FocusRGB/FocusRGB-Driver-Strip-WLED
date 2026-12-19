# FocusRGB WLED strip driver

This Windows driver sends native FocusRGB frames to WLED controllers on a trusted LAN.
It supports FocusRGB plugin protocol 1.5, Windows x64 and ARM64, and the .NET 10 runtime.

## Install and configure

If you have version 0.1.0, remove `driver-strip-wled` before installing `driver-wled`
as a new plugin. The plugin ID changed in 0.1.1.

1. Use FocusRGB's custom ZIP installation with `FocusRGB-Driver-WLED.zip`. Enable the driver.
2. Keep the PC and controllers on the same multicast network for automatic discovery
   (`_wled._tcp.local.`). If multicast is blocked, open plugin settings and enter comma-separated
   IPv4 addresses or hostnames under **Manual WLED addresses**, for example `192.168.1.30, desk.local`.
   Restart the driver after saving. Only private and link-local IPv4 destinations are queried.
3. Check that the PC can reach each controller over HTTP on port 80 and send UDP to its
   advertised port (default 21324). WLED must accept realtime UDP input.
4. Select the strip in Devices and apply native setup. Use only one writer per controller.

Every scan checks up to 64 addresses, manual entries first. The driver reads `/json/info`
and presents one zone in LED index order. Known offline devices retain their MAC identity.
Two addresses claiming the same MAC disable output for that MAC until a scan resolves the conflict.
Discovery repeats after ten seconds. LAN discovery and realtime UDP are unauthenticated.

Frames use DNRGB packets of up to 489 LEDs. Release drains the current write through the SDK.
There is no background frame queue or keepalive. WLED should resume its own preset about
two seconds after the last packet. The driver never changes presets or SignalRGB settings.

## Build and verify

Use the .NET 10 SDK specified in `global.json` and PowerShell. NuGet supplies
`FocusRgb.PluginSdk` 1.5.0 and Zeroconf. No other repository or hardware is required.

```powershell
dotnet restore Wled.slnx
dotnet build Wled.slnx -c Release --no-restore --disable-build-servers
$env:MSBUILDDISABLENODEREUSE = '1'
dotnet test --solution Wled.slnx -c Release --no-build
powershell -NoProfile -ExecutionPolicy Bypass -File package.ps1
dotnet build-server shutdown
```

Tests use fake discovery, HTTP and UDP. The package script publishes and verifies the archive
under `build/artifacts/`. The inner `SHA256SUMS` covers the payload. The adjacent
`SHA256SUMS` covers the ZIP and the published manifest.
