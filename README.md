<p align="center">
  <img src="docs/logo.png" width="88" alt="TrayMeter logo">
</p>

<h1 align="center">TrayMeter</h1>

<p align="center">
  <b>CPU · GPU · RAM · Disk · Network — live on your taskbar. Windows and Linux.</b><br>
  Hover a graph to see which programs use it most. Click it for Task Manager.
</p>

<p align="center">
  <a href="https://github.com/Watcher3056/TrayMeter/releases/latest"><img src="https://img.shields.io/github/v/release/Watcher3056/TrayMeter?label=download&style=for-the-badge&color=0067C0" alt="Download"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-1f6feb?style=for-the-badge&logo=windows" alt="Windows 10 | 11">
  <img src="https://img.shields.io/badge/Linux-X11%20%7C%20Wayland-e8a317?style=for-the-badge&logo=linux&logoColor=white" alt="Linux X11 | Wayland">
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

### Windows

1. Download **TrayMeter-Setup.exe** from [Releases](https://github.com/Watcher3056/TrayMeter/releases/latest).
2. Run it. It installs for your user only, with no admin prompt.
3. If Windows says *"Windows protected your PC"* (the app isn't code-signed), choose **More info → Run anyway**.

Uninstall it in **Settings → Apps → TrayMeter**. The release also has a portable `TrayMeter.exe`.

**Using it:** left-click a graph for Task Manager. Right-click for where to show it, which graphs, the style and autostart.

> **Graphs by the tray:** Windows lets only *you* put a new icon on the taskbar. If a graph doesn't show up there, drag its TrayMeter icon out of **^** once.

Made and tested on Windows 11; Windows 10 (1709 or newer) is supported.

### Linux

Download the package for your distro from [Releases](https://github.com/Watcher3056/TrayMeter/releases/latest) and install it; the libraries it needs come from your distro.

| Distro | Install |
|---|---|
| Ubuntu, Debian, Mint, Pop!_OS | `sudo apt install ./traymeter_1.2.0_all.deb` |
| Fedora | `sudo dnf install ./traymeter-1.2.0-1.noarch.rpm` |
| openSUSE | `sudo zypper install ./traymeter-1.2.0-1.noarch.rpm` |
| Arch, Manjaro, EndeavourOS | `sudo pacman -U ./traymeter-1.2.0-1-any.pkg.tar.zst` |
| Anything else | unpack `traymeter-linux-1.2.0.tar.gz`, then `./install.sh` |

Start **TrayMeter** from your app menu. You get the same compact cards as on Windows:

- **GNOME and KDE Plasma:** right in the top bar / panel, next to the tray. Hover for the top-3, click for System Monitor, right-click for settings. On GNOME, log out and back in once after installing. On KDE, if they don't appear, right-click the panel → **Add Widgets** → **TrayMeter**.
- **Everywhere else:** each graph is a compact card in the tray; its menu shows the top-3.

Turn on **Desktop widget** in the menu for the big view with the hover card.

Tested on GNOME, KDE Plasma 5 and 6, Xfce and Sway, on X11 and Wayland. Also works with Cinnamon, MATE, Budgie, LXQt and Hyprland (Waybar).

## Build from source

No SDK needed, Windows already has the C# compiler:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

You get the portable `dist\TrayMeter.exe`, plus the installer `dist\TrayMeter-Setup.exe` if [Inno Setup](https://jrsoftware.org/isinfo.php) is installed (the release builds use it).

Linux packages: `bash linux/build-packages.sh` (`rpmbuild` is needed for the .rpm).

## License

[MIT](LICENSE)
