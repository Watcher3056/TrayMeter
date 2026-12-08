#!/usr/bin/env bash
# Builds the Linux packages into dist-linux/ from one file tree (stage/):
#   traymeter_<ver>_all.deb          Ubuntu, Debian, Mint, Pop!_OS, elementary, Zorin...
#   traymeter-<ver>-1.noarch.rpm     Fedora, openSUSE (when rpmbuild is installed)
#   arch/                            PKGBUILD + files (CI builds the Arch package from it)
#   traymeter-linux-<ver>.tar.gz     any distro: ./install.sh
# Each package carries the app, the GNOME Shell extension and the Plasma 5/6 widgets.
set -euo pipefail
cd "$(dirname "$0")/.."
VER=$(sed -n 's/^VERSION = "\(.*\)"/\1/p' linux/traymeter.py)
OUT=dist-linux
rm -rf "$OUT"
mkdir -p "$OUT"

# --- the file tree every package installs
S="$OUT/stage"
install -Dm755 linux/traymeter.py "$S/usr/bin/traymeter"
sed -i '1s|.*|#!/usr/bin/python3|' "$S/usr/bin/traymeter"
install -Dm644 linux/packaging/traymeter.desktop "$S/usr/share/applications/traymeter.desktop"
install -Dm644 docs/logo.png "$S/usr/share/icons/hicolor/256x256/apps/traymeter.png"
install -Dm644 LICENSE "$S/usr/share/licenses/traymeter/LICENSE"
EXT=traymeter@watcher3056.github.io
mkdir -p "$S/usr/share/gnome-shell/extensions/$EXT"
cp linux/gnome-extension/$EXT/* "$S/usr/share/gnome-shell/extensions/$EXT/"
for v in 6 5; do
  id=io.github.watcher3056.traymeter; [ "$v" = 5 ] && id=$id.plasma5
  d="$S/usr/share/plasma/plasmoids/$id"
  mkdir -p "$d/contents/ui"
  cp "linux/plasmoid/plasma$v/metadata.json" "$d/"
  cp "linux/plasmoid/plasma$v/contents/ui/main.qml" linux/plasmoid/shared/*.qml "$d/contents/ui/"
done
chmod -R u=rwX,go=rX "$S/usr/share"
tar -C "$S" -czf "$OUT/stage.tar.gz" usr

# --- .deb
D=$(mktemp -d)
cp -a "$S/usr" "$D/"
mkdir -p "$D/usr/share/doc/traymeter" "$D/DEBIAN"
mv "$D/usr/share/licenses/traymeter/LICENSE" "$D/usr/share/doc/traymeter/copyright"
rm -r "$D/usr/share/licenses"
sed "s/@VERSION@/$VER/" linux/packaging/debian-control > "$D/DEBIAN/control"
dpkg-deb --root-owner-group --build "$D" "$OUT/traymeter_${VER}_all.deb"

# --- .rpm
if command -v rpmbuild >/dev/null 2>&1; then
  R=$(mktemp -d)
  mkdir -p "$R/SOURCES" "$R/SPECS"
  cp "$OUT/stage.tar.gz" "$R/SOURCES/"
  sed "s/@VERSION@/$VER/" linux/packaging/traymeter.spec > "$R/SPECS/traymeter.spec"
  rpmbuild --quiet --define "_topdir $R" -bb "$R/SPECS/traymeter.spec"
  cp "$R"/RPMS/noarch/*.rpm "$OUT/"
fi

# --- Arch: recipe + the file tree
mkdir -p "$OUT/arch"
sed "s/@VERSION@/$VER/" linux/packaging/PKGBUILD > "$OUT/arch/PKGBUILD"
cp "$OUT/stage.tar.gz" "$OUT/arch/"

# --- any distro: tarball with install.sh
T="$OUT/traymeter-$VER"
mkdir -p "$T"
cp -a "$S/usr" "$T/files"
cp linux/install.sh LICENSE "$T/"
chmod +x "$T/install.sh"
tar -C "$OUT" -czf "$OUT/traymeter-linux-$VER.tar.gz" "traymeter-$VER"
rm -rf "$T"

ls -la "$OUT"
