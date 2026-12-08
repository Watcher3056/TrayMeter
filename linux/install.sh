#!/bin/sh
# TrayMeter installer for any Linux. Installs the libraries it needs with your package manager,
# then TrayMeter itself (plus its GNOME Shell extension and Plasma widgets):
# for your user (~/.local), or system-wide (/usr/local) when run as root.
#   ./install.sh               install
#   ./install.sh --uninstall   remove
set -e
here=$(cd "$(dirname "$0")" && pwd)
if [ "$(id -u)" = 0 ]; then prefix=/usr/local; sudo=""; else prefix="$HOME/.local"; sudo="sudo"; fi
bin="$prefix/bin"
share="$prefix/share"
ext=traymeter@watcher3056.github.io

if [ "${1:-}" = "--uninstall" ]; then
  rm -rf "$bin/traymeter" "$share/applications/traymeter.desktop" \
         "$share/icons/hicolor/256x256/apps/traymeter.png" \
         "$share/gnome-shell/extensions/$ext" \
         "$share/plasma/plasmoids/io.github.watcher3056.traymeter" \
         "$share/plasma/plasmoids/io.github.watcher3056.traymeter.plasma5" \
         "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/traymeter.desktop"
  echo "TrayMeter removed. (Settings stay in ${XDG_CONFIG_HOME:-$HOME/.config}/traymeter.)"
  exit 0
fi

echo "Installing the libraries TrayMeter needs..."
if command -v apt-get >/dev/null 2>&1; then
  $sudo apt-get install -y python3 python3-gi python3-gi-cairo python3-cairo gir1.2-gtk-3.0 gir1.2-ayatanaappindicator3-0.1
  $sudo apt-get install -y gir1.2-gtklayershell-0.1 fonts-roboto-unhinted || true
elif command -v dnf >/dev/null 2>&1; then
  $sudo dnf install -y python3 python3-gobject python3-cairo gtk3 libayatana-appindicator-gtk3
  $sudo dnf install -y gtk-layer-shell google-roboto-condensed-fonts || true
elif command -v zypper >/dev/null 2>&1; then
  $sudo zypper --non-interactive install python3 python3-gobject python3-gobject-Gdk python3-gobject-cairo \
        python3-cairo typelib-1_0-Gtk-3_0 typelib-1_0-AyatanaAppIndicator3-0_1
  $sudo zypper --non-interactive install typelib-1_0-GtkLayerShell-0_1 google-roboto-fonts || true
elif command -v pacman >/dev/null 2>&1; then
  $sudo pacman -S --needed --noconfirm python python-gobject python-cairo gtk3 libayatana-appindicator ttf-roboto
  $sudo pacman -S --needed --noconfirm gtk-layer-shell || true
else
  echo "Unknown package manager. Install these yourself: Python 3, PyGObject (GTK 3 + cairo), Ayatana AppIndicator."
fi

f="$here/files"
install -Dm755 "$f/bin/traymeter" "$bin/traymeter"
install -Dm644 "$f/share/applications/traymeter.desktop" "$share/applications/traymeter.desktop"
install -Dm644 "$f/share/icons/hicolor/256x256/apps/traymeter.png" "$share/icons/hicolor/256x256/apps/traymeter.png"
mkdir -p "$share/gnome-shell/extensions" "$share/plasma/plasmoids"
cp -r "$f/share/gnome-shell/extensions/$ext" "$share/gnome-shell/extensions/"
cp -r "$f/share/plasma/plasmoids/"* "$share/plasma/plasmoids/"
if [ "$prefix" = "$HOME/.local" ]; then
  sed -i "s|^Exec=traymeter|Exec=$bin/traymeter|" "$share/applications/traymeter.desktop"
fi
echo "TrayMeter installed. Start it from your app menu, or run: $bin/traymeter"
echo "GNOME: log out and back in once, so the top bar picks up the TrayMeter extension."
