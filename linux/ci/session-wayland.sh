#!/usr/bin/env bash
# Live test on Wayland: Sway (headless) with Waybar's tray, TrayMeter running natively on Wayland,
# the desktop widget as a layer-shell surface, and the top-3 card on hover. Output goes to shots/.
set -u
mkdir -p shots
export DEBIAN_FRONTEND=noninteractive
sudo apt-get update -qq
sudo -E apt-get install -y -qq --no-install-recommends ./pkgs/traymeter_*_all.deb gir1.2-gtklayershell-0.1 \
  sway waybar grim wlrctl dbus-x11 fonts-dejavu-core fonts-roboto-unhinted fonts-font-awesome >/dev/null

export XDG_RUNTIME_DIR=/tmp/xdg-$UID
mkdir -p -m 700 "$XDG_RUNTIME_DIR"
eval "$(dbus-launch --sh-syntax)"
mkdir -p ~/.config/sway ~/.config/waybar
cat >~/.config/sway/config <<'EOF'
output HEADLESS-1 resolution 1280x720 bg #24304a solid_color
bar {
  swaybar_command waybar
}
EOF
cat >~/.config/waybar/config <<'EOF'
{ "position": "bottom", "height": 36,
  "modules-right": ["tray", "clock"],
  "tray": { "icon-size": 24, "spacing": 8 } }
EOF

WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman sway >shots/sway.log 2>&1 &
sleep 6
export WAYLAND_DISPLAY=$(ls "$XDG_RUNTIME_DIR" | grep -m1 '^wayland-[0-9]*$')
export SWAYSOCK=$(ls "$XDG_RUNTIME_DIR"/sway-ipc.*.sock | head -n1)
echo "WAYLAND_DISPLAY=$WAYLAND_DISPLAY SWAYSOCK=$SWAYSOCK" >shots/env.log
grim shots/wayland-desktop-only.png

TRAYMETER_DEBUG=1 GDK_BACKEND=wayland XDG_CURRENT_DESKTOP=sway XDG_SESSION_TYPE=wayland \
  traymeter --metrics cpu,gpu,ram,disk,net --desktop >shots/traymeter.log 2>&1 &
sleep 12
grim shots/wayland-1-running.png

# the widget sits at the default spot: 24 px from the right edge, 48 px from the top (300 px wide)
x=$((1280 - 300 - 24 + 60)); y=$((48 + 30))
# headless Sway has no mouse: add a virtual one (wlr-virtual-pointer), then move it over the widget
wlrctl pointer move 0 0 >/dev/null 2>&1
swaymsg seat - cursor set $x $y >/dev/null
sleep 1
for i in 1 2 3 4; do wlrctl pointer move 1 1 >/dev/null 2>&1; sleep 0.3; done
sleep 4
grim shots/wayland-2-hover.png

# open the CPU tray icon's menu (Waybar tray, first icon)
swaymsg seat - cursor set 1110 701 >/dev/null
sleep 1
wlrctl pointer move 1 0 >/dev/null 2>&1
wlrctl pointer click left >/dev/null 2>&1
sleep 3
grim shots/wayland-3-menu.png
swaymsg -t get_tree >shots/tree.json
pgrep -a traymeter >>shots/traymeter.log || echo "traymeter is NOT running" >>shots/traymeter.log
