# Sonos Tray

A small Windows tray app for controlling Sonos speakers: now playing, volume, mute and linking, one click from the taskbar.

It is a single ~80 KB executable built from one C# file with the compiler that already ships with Windows, so there's nothing to install to build it. It talks to the speakers directly on your local network, with no Sonos account and no cloud.

## Features

- **Tray panel** (left-click the icon). Opens instantly from the last known state, then updates within a moment. While it's open, it refreshes every 2 s.
  - One card per speaker or linked group, showing album art, title and artist, plus previous / play-pause / next.
  - TV and line-in sources are labelled, with the transport buttons disabled, so you can't accidentally stop TV audio.
  - Windows 11-style volume sliders: click to jump, scroll wheel, and arrow keys all work.
  - Mute by clicking the speaker icon. Moving a muted slider unmutes it.
  - Linked groups have a group slider plus one slider per speaker. Moving the group slider scales the speakers proportionally, and their sliders follow live.
  - **Match volumes** appears when the speakers in a group are at different levels.
  - **Link speakers / Unlink speakers**.
- **Middle-click** the icon to play or pause.
- **Right-click** the icon to link or unlink, toggle Start with Windows, find speakers again, or exit.
- Follows the Windows light/dark mode and accent color, and updates live when you change them.
- The tooltip shows what's playing.

## Build and install

```powershell
.\build.ps1
& .\bin\SonosTray.exe --install
```

`--install` does four things:

- copies the app to `%LOCALAPPDATA%\SonosTray`
- registers it to start with Windows (HKCU `Run` key)
- adds a "Sonos Tray" Start menu shortcut
- starts it

To update, build and run `--install` again. It replaces the running copy.

To uninstall:

1. Choose Exit from the tray menu.
2. Untick "Start with Windows" first, or delete the `SonosTray` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
3. Delete `%LOCALAPPDATA%\SonosTray` and the Start menu shortcut.

## How it works

- **Discovery:** SSDP on the local network (`urn:schemas-upnp-org:device:ZonePlayer:1`). The speakers' IPs are cached in `speakers.txt` next to the exe, and discovery runs again if they stop answering.
- **Control:** the speakers' local UPnP/SOAP services on port 1400:
  - `ZoneGroupTopology` for groups
  - `AVTransport` for playback, track info and linking
  - `RenderingControl` for per-speaker volume and mute
  - `GroupRenderingControl` for group volume and mute
- **Threading:** all speaker calls run in order on one background thread, so the UI never blocks. Slider movements are batched every 50 ms, and only one send is in flight at a time.
- **Album art:** fetched in the background and cached as small thumbnails.

Requires Windows 10/11 with .NET Framework 4.x (built in).

## Debugging

```powershell
& .\bin\SonosTray.exe --render "$env:TEMP\sonos.png" dark   # or: light
```

This draws the panel off-screen to a PNG, and writes the fetch timings and the parsed now-playing state next to it.
