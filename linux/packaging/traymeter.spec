# One noarch package for Fedora and openSUSE: their library packages have different names,
# so the dependencies say "this one or that one".
Name:           traymeter
Version:        @VERSION@
Release:        1
Summary:        CPU, GPU, RAM, disk and network in the panel, tray and on the desktop
License:        MIT
URL:            https://github.com/Watcher3056/TrayMeter
BuildArch:      noarch
Source0:        stage.tar.gz

Requires:       python3
Requires:       (python3-gobject or python3-gobject-Gdk)
Requires:       (python3-cairo or python3-gobject-cairo)
Requires:       (gtk3 or typelib-1_0-Gtk-3_0)
Requires:       (libayatana-appindicator-gtk3 or typelib-1_0-AyatanaAppIndicator3-0_1)
# openSUSE splits GTK and cairo support of PyGObject into their own packages
Requires:       (python3-gobject-Gdk if typelib-1_0-Gtk-3_0)
Requires:       (python3-gobject-cairo if typelib-1_0-Gtk-3_0)
Recommends:     (gtk-layer-shell or typelib-1_0-GtkLayerShell-0_1)
# the narrow font for the numbers (Fedora / openSUSE names); any font works without it
Recommends:     google-roboto-condensed-fonts
Recommends:     google-roboto-fonts

%description
TrayMeter shows live graphs of CPU, GPU, RAM, disk and network as compact cards
in the panel (GNOME extension, Plasma widget) or in the tray, with an optional
desktop widget and the top-3 programs behind every graph. X11 and Wayland.

%prep

%build

%install
mkdir -p %{buildroot}
tar -xzf %{SOURCE0} -C %{buildroot}

%files
%{_bindir}/traymeter
%{_datadir}/applications/traymeter.desktop
%{_datadir}/icons/hicolor/256x256/apps/traymeter.png
%{_datadir}/licenses/traymeter/LICENSE
%{_datadir}/gnome-shell/extensions/traymeter@watcher3056.github.io/
%{_datadir}/plasma/plasmoids/io.github.watcher3056.traymeter/
%{_datadir}/plasma/plasmoids/io.github.watcher3056.traymeter.plasma5/
