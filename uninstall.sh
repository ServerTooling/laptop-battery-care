#!/bin/sh
# Removes Battery Care. Usage: sudo ./uninstall.sh
# Leaves the charge limit and shutdown level as they are. See the README to undo those.
[ -n "$DESTDIR" ] || [ "$(id -u)" = 0 ] || { echo "Please run this with sudo." >&2; exit 1; }
[ -n "$DESTDIR" ] || systemctl disable --now battery-care-limit.service battery-care-guard.service 2>/dev/null
LIB=$DESTDIR/usr/local/lib/battery-care
rm -f "$LIB/battery_care.py" "$LIB/battery-care-helper" "$LIB/battery-care-guard" "$LIB/applesmc.ko" "$DESTDIR/etc/battery-care.conf" \
      "$DESTDIR/usr/local/share/applications/local.BatteryCare.desktop" "$DESTDIR/etc/systemd/system/battery-care-limit.service" "$DESTDIR/etc/systemd/system/battery-care-guard.service"
rmdir "$LIB" 2>/dev/null
[ -n "$DESTDIR" ] || systemctl daemon-reload 2>/dev/null
echo "Removed."
