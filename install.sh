#!/bin/sh
# Installs Battery Care for all users. Usage: sudo ./install.sh [--with-mac-driver]
# DESTDIR=/some/folder installs into that folder instead, without needing root.
set -e
cd "$(dirname "$0")"
LIB=$DESTDIR/usr/local/lib/battery-care
mac=
case $1 in '') ;; --with-mac-driver) mac=1;; *) echo "Usage: sudo ./install.sh [--with-mac-driver]" >&2; exit 1;; esac
[ -n "$DESTDIR" ] || [ "$(id -u)" = 0 ] || { echo "Please run this with sudo." >&2; exit 1; }
/usr/bin/python3 -c 'import gi; gi.require_version("Gtk","4.0"); gi.require_version("Adw","1"); from gi.repository import Gtk, Adw; assert (Gtk.get_major_version(), Gtk.get_minor_version()) >= (4, 14)' 2>/dev/null ||
    { echo "Missing: GTK 4.14 or newer, libadwaita and PyGObject. See the README." >&2; exit 1; }
for tool in pkexec flock; do command -v $tool >/dev/null || { echo "Missing: $tool. See the README." >&2; exit 1; }; done
if [ -n "$mac" ]; then
    grep -q '^Apple' /sys/class/dmi/id/sys_vendor || { echo "--with-mac-driver is only for Intel MacBooks." >&2; exit 1; }
    build=$(mktemp -d); trap 'rm -rf "$build"' EXIT
    cp driver/applesmc.c driver/Makefile "$build/"
    make -C "$build" || { echo "The Mac driver did not build. Nothing was installed." >&2; exit 1; }
fi
install -d "$LIB" "$DESTDIR/usr/local/share/applications" "$DESTDIR/etc/systemd/system"
install -m 755 src/battery_care.py src/battery-care-helper src/battery-care-guard "$LIB/"
[ -z "$mac" ] || install -m 644 "$build/applesmc.ko" "$LIB/"
install -m 644 data/local.BatteryCare.desktop "$DESTDIR/usr/local/share/applications/"
install -m 644 data/battery-care-limit.service data/battery-care-guard.service "$DESTDIR/etc/systemd/system/"
if [ -z "$DESTDIR" ] && command -v systemctl >/dev/null; then systemctl daemon-reload; systemctl enable battery-care-limit.service; systemctl enable --now battery-care-guard.service; fi
echo "Installed. Open Battery Care from your apps menu."
