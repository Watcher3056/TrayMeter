<p align="center">
  <img src="docs/logo.png" width="88" alt="TrayMeter logo">
</p>

<h1 align="center">TrayMeter</h1>

<p align="center">
  <b>CPU · GPU · RAM · Disk · Network — live on your Windows taskbar.</b><br>
  Hover a graph to see which programs use it most. Click it for Task Manager.
</p>

<p align="center">
  <a href="https://github.com/Watcher3056/TrayMeter/releases/latest"><img src="https://img.shields.io/github/v/release/Watcher3056/TrayMeter?label=download&style=for-the-badge&color=0067C0" alt="Download"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-1f6feb?style=for-the-badge&logo=windows" alt="Windows 10 | 11">
  <img src="https://img.shields.io/badge/license-MIT-555?style=for-the-badge" alt="MIT license">
</p>

![TrayMeter on the taskbar, with the top-3 card open](docs/hero.png)

## What it does

- **Lives on the taskbar.** Next to the weather, or by the tray, where Windows moves the other icons aside. Short on room? It turns compact.
- **Top-3 on hover.** Which programs load the CPU, GPU, RAM, disk or network, averaged over 5 seconds.
- **Desktop widget.** Drag it anywhere. It stays under your windows and steps aside from desktop icons.
- **Tray icons.** Classic mini-graphs, if you prefer them.
- **Light.** About 2% of one CPU core. No admin rights, nothing sent anywhere.

<table>
  <tr>
    <td><img src="docs/desktop.png" alt="Desktop widget"></td>
    <td><img src="docs/compact.png" alt="Compact cards and tray icons"></td>
  </tr>
  <tr>
    <td align="center">Desktop widget</td>
    <td align="center">Compact cards · tray icons</td>
  </tr>
</table>

## Install

1. Download **TrayMeter-Setup.exe** from [Releases](https://github.com/Watcher3056/TrayMeter/releases/latest).
2. Run it. It installs for your user only, with no admin prompt.
3. If Windows says *"Windows protected your PC"* (the app isn't code-signed), choose **More info → Run anyway**.

Uninstall it in **Settings → Apps → TrayMeter**. The release also has a portable `TrayMeter.exe`.

**Using it:** left-click a graph for Task Manager. Right-click for where to show it, which graphs, the style and autostart.

> **Graphs by the tray:** Windows lets only *you* put a new icon on the taskbar. If a graph doesn't show up there, drag its TrayMeter icon out of **^** once.

Made and tested on Windows 11; Windows 10 (1709 or newer) is supported.

## Build from source

No SDK needed, Windows already has the C# compiler:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

You get `dist\TrayMeter-Setup.exe` and `dist\TrayMeter.exe`.

## License

[MIT](LICENSE)
