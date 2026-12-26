# DesktopGif

Play animated GIFs on your Windows desktop. Only the GIF shows: no window frame, taskbar button or tray icon. Everything is controlled by right-clicking it.

## Download

Get [`DesktopGif.exe`](DesktopGif.exe), double-click it and choose a GIF. There is nothing to install.

The app isn't code-signed, so Windows SmartScreen may warn you the first time you run a downloaded copy.

## Using it

| To | Do this |
| --- | --- |
| Move | Drag the GIF |
| Resize | Drag a corner or edge, or scroll the mouse wheel over it |
| Everything else | Right-click the GIF |

The right-click menu can:

- change the GIF, or add more
- set the size, from 25% to 400%
- keep it always on top, or behind everything on the wallpaper
- bring it forward or send it backward one window at a time
- keep it just in front of one particular app
- start with Windows

GIFs come back with the same position, size and layer the next time the app opens. If one gets buried behind other windows, open the app again to bring it to the front.

## Building

Requires Windows 10 or 11. The build uses the C# compiler that comes with Windows, so there is nothing to install:

```powershell
powershell -ExecutionPolicy Bypass -File source\build.ps1
```

To change the icon, replace `source\icon-source.gif`, run `source\make-icon.ps1`, then build again.

## Where settings are kept

- Open GIFs and their layout: `%APPDATA%\DesktopGif\gifs.txt`
- "Start with Windows": a `DesktopGif` entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`
