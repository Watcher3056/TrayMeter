#!/usr/bin/env bash
# Live test on X11: a real desktop (xfce | kde | kde6 | gnome) on a virtual screen with TrayMeter running.
#   xfce         compact cards as tray icons
#   gnome, kde   the app turns on its panel module by itself: cards in the top bar / Plasma 5 panel
#   kde6         the Plasma 6 widget in Plasma's widget viewer (Arch Linux container; the workflow
#                installs the packages and runs this as a normal user)
# Each run: the desktop widget, hover -> top-3 card, right-click -> menu. Screenshots and logs go to shots/.
set -u
DE="$1"
mkdir -p shots
if [ "$(id -u)" = 0 ]; then sudo=""; else sudo="sudo -E"; fi
if [ "$DE" != kde6 ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt() { $sudo apt-get install -y -qq --no-install-recommends "$@" >/dev/null; }
  $sudo apt-get update -qq
  apt ./pkgs/traymeter_*_all.deb fonts-roboto-unhinted xvfb dbus-x11 x11-utils imagemagick xdotool fonts-dejavu-core at-spi2-core
  case "$DE" in
    xfce)  apt xfce4-panel xfwm4 xfconf xfce4-settings ;;
    kde)   apt plasma-desktop plasma-workspace kwin-x11 plasma-framework qml-module-org-kde-kirigami2 breeze ;;
    gnome) apt gnome-shell gnome-shell-extension-appindicator gnome-session-bin yaru-theme-gnome-shell yaru-theme-icon adwaita-icon-theme librsvg2-common ;;
  esac
fi

export DISPLAY=:99 XDG_SESSION_TYPE=x11 LIBGL_ALWAYS_SOFTWARE=1
export XDG_RUNTIME_DIR=/tmp/xdg-$UID
mkdir -p -m 700 "$XDG_RUNTIME_DIR"
Xvfb :99 -screen 0 1280x720x24 >shots/xvfb.log 2>&1 &
sleep 2
DBUS_SESSION_BUS_ADDRESS=$(dbus-daemon --session --fork --print-address)
export DBUS_SESSION_BUS_ADDRESS

case "$DE" in
  xfce)
    export XDG_CURRENT_DESKTOP=XFCE
    d=~/.config/xfce4/xfconf/xfce-perchannel-xml
    mkdir -p "$d"
    cat >"$d/xfce4-panel.xml" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<channel name="xfce4-panel" version="1.0">
  <property name="configver" type="int" value="2"/>
  <property name="panels" type="array">
    <value type="int" value="1"/>
    <property name="panel-1" type="empty">
      <property name="position" type="string" value="p=8;x=640;y=700"/>
      <property name="length" type="uint" value="100"/>
      <property name="position-locked" type="bool" value="true"/>
      <property name="size" type="uint" value="36"/>
      <property name="plugin-ids" type="array">
        <value type="int" value="1"/>
        <value type="int" value="2"/>
        <value type="int" value="3"/>
      </property>
    </property>
  </property>
  <property name="plugins" type="empty">
    <property name="plugin-1" type="string" value="separator">
      <property name="expand" type="bool" value="true"/>
      <property name="style" type="uint" value="0"/>
    </property>
    <property name="plugin-2" type="string" value="systray"/>
    <property name="plugin-3" type="string" value="clock"/>
  </property>
</channel>
EOF
    xfwm4 --compositor=on >shots/wm.log 2>&1 &
    sleep 2
    xfce4-panel >shots/panel.log 2>&1 &
    ;;
  kde)
    export XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true KDE_SESSION_VERSION=5 QT_QUICK_BACKEND=software KWIN_COMPOSE=N
    export QT_LOGGING_RULES="qml.debug=true;js.debug=true"
    kwin_x11 >shots/wm.log 2>&1 &
    kded5 >shots/kded.log 2>&1 &          # a real Plasma session runs it: it hosts the tray's StatusNotifierWatcher
    sleep 3
    plasmashell >shots/panel.log 2>&1 &
    ;;
  kde6)
    # Plasma 6 has no X11 session any more and its KWin needs a GPU, which CI machines lack:
    # the widget runs in Plasma's own viewer instead, laid out as in a bottom panel
    export XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true KDE_SESSION_VERSION=6 QT_QUICK_BACKEND=software QT_QPA_PLATFORM=xcb
    export QT_LOGGING_RULES="qml.debug=true;js.debug=true" QT_FORCE_STDERR_LOGGING=1
    kded6 >shots/kded.log 2>&1 &
    plasmoidviewer -c org.kde.panel -a io.github.watcher3056.traymeter -l bottomedge -f horizontal -s 900x120 >shots/panel.log 2>&1 &
    ;;
  gnome)
    export XDG_CURRENT_DESKTOP=ubuntu:GNOME XDG_SESSION_DESKTOP=ubuntu GNOME_SHELL_SESSION_MODE=ubuntu
    gsettings set org.gnome.shell disable-user-extensions false
    gsettings set org.gnome.shell enabled-extensions "['ubuntu-appindicators@ubuntu.com']"
    gnome-shell --x11 --replace >shots/panel.log 2>&1 &
    ;;
esac
sleep 25
case "$DE" in gnome) xdotool key Escape ;; esac     # GNOME starts in the overview
sleep 2
import -window root "shots/$DE-desktop-only.png"

TRAYMETER_DEBUG=1 traymeter --metrics cpu,gpu,ram,disk,net --desktop >shots/traymeter.log 2>&1 &
sleep 15
import -window root "shots/$DE-1-running.png"

# hover the first row of the desktop widget: the top-3 card should open
wid=$(xdotool search --onlyvisible --name '^TrayMeter$' | head -n1)
if [ -n "$wid" ]; then
  eval "$(xdotool getwindowgeometry --shell "$wid")"
  xdotool mousemove $((X + 60)) $((Y + 30))
  sleep 1
  xdotool mousemove $((X + 62)) $((Y + 32))
  sleep 4
  import -window root "shots/$DE-2-hover.png"
  echo "widget at $X,$Y ${WIDTH}x$HEIGHT" >>shots/traymeter.log
else
  echo "desktop widget window not found" >>shots/traymeter.log
fi

# where the CPU card is: the panel modules log it; the tray icons sit at known spots
pos=$(grep -ao '\[traymeter\] card cpu [0-9-]* [0-9-]*' shots/panel.log | tail -n1 | awk '{print $4, $5}')
if [ -n "$pos" ]; then
  set -- $pos; tx=$1; ty=$2
  echo "panel card cpu at $tx,$ty" >>shots/traymeter.log
else
  echo "no panel card logged: using the tray icon spot" >>shots/traymeter.log
  case "$DE" in
    xfce)  tx=1134; ty=703 ;;
    gnome) tx=1136; ty=16 ;;
    *)     tx=1012; ty=698 ;;
  esac
fi
# hover the CPU card / icon: the top-3 tip
xdotool mousemove $((tx - 3)) "$ty"
sleep 1
xdotool mousemove "$tx" "$ty"
sleep 4
import -window root "shots/$DE-3-card-hover.png"
# panel cards: right-click opens the menu; tray icons: any click
if [ -n "$pos" ]; then xdotool click 3; else xdotool click 1; fi
sleep 3
import -window root "shots/$DE-4-menu.png"
xdotool key Escape
sleep 1
pgrep -a traymeter >>shots/traymeter.log || echo "traymeter is NOT running" >>shots/traymeter.log
ls -la "$XDG_RUNTIME_DIR/traymeter" >>shots/traymeter.log 2>&1
cat ~/.config/traymeter/settings.json >>shots/traymeter.log 2>&1
grep -aq 'card cpu' shots/panel.log || [ "$DE" = xfce ]    # fail the job when a panel widget never drew its cards
