# Battery Care

A small app for looking after a laptop battery.

This page covers the Linux version. The Windows version is separate code, in [`windows/`](windows/README.md), and hasn't been tested yet.

![Battery Care on a simulated ThinkPad](docs/screenshot.png)

- **Overview:** charge, time left, health, cycles, temperature and power
- **Charge limit:** stop charging at 50 to 100% (on laptops that support it)
- **Automatic shutdown:** turn off at 5 to 40% instead of draining to empty
- **History:** charge and power graphs from UPower's own records
- **Details:** raw readings, a report to copy, and a CSV log while the app is open

## Status

Early. It has been used on one real computer, a MacBookPro12,1 on Ubuntu 26.04. Other laptops have only been simulated by the tests. Reports are welcome: please include the text from **Details > Copy report**.

## Will it work on my laptop?

| Feature | Needs |
|---|---|
| Stats | Any Linux laptop battery |
| History | UPower |
| Automatic shutdown | UPower and systemd |
| Charge limit | A `charge_control_end_threshold` file for your battery, or an Intel MacBook with the optional driver below |

To check for the charge limit:

    ls /sys/class/power_supply/BAT*/charge_control_end_threshold

If the file exists, the app uses it and needs no extra driver. Some models only accept certain values. If you use TLP or another tool to set a charge limit, use only one of them, or they will overwrite each other.

If a laptop has two batteries, the app shows and controls only the first.

## Install

You need Python 3, PyGObject, GTK 4.14 or newer, libadwaita, polkit and `flock`. On Ubuntu:

    sudo apt install python3-gi gir1.2-gtk-4.0 gir1.2-adw-1 pkexec util-linux upower

Then, from this folder:

    sudo ./install.sh

On most laptops the charge limit is forgotten at power-off, so the installer adds a small service that applies your saved limit at startup.

## Intel MacBooks (experimental)

**Warning: this loads a modified kernel driver. A faulty kernel driver can freeze your computer. Save your work first.**

Some Intel Macs store a charge limit in the SMC, under a key named `BCLM`. The standard `applesmc` driver can't write it, so `driver/` has a copy of that driver from Linux 7.0 with one setting added. `driver/charge-limit.patch` shows every change.

    sudo apt install make gcc linux-headers-$(uname -r)
    sudo ./install.sh --with-mac-driver

- The app loads the modified driver only while changing the limit, then puts the normal one back.
- It is built for the kernel you are running. After a kernel update, run the installer again. Until then the app refuses to change the limit.
- It has only been built and tested on kernel 7.0. Secure Boot will block it unless you sign it yourself.
- Confirmed on one MacBookPro12,1: with the limit at 75%, it charged from 66%, stopped at 75% and held there while plugged in. Other models are untested, so check yours before relying on it.
- Resetting the SMC probably clears the limit. Check it in the app afterwards.

## Undo and uninstall

Set the charge limit back to 100 in the app first, then:

    sudo ./uninstall.sh

To undo the shutdown level, delete `/etc/UPower/UPower.conf.d/90-battery-care.conf`. On older UPower versions without that folder, restore `/etc/UPower/UPower.conf.battery-care-backup` instead, which holds the settings from before your latest change. Then run `sudo systemctl restart upower`.

Your readings are in `~/.local/share/battery-care-data`.

## How it is built

- `src/battery_care.py` is the app. It runs as you, never as root.
- `src/battery-care-helper` is the only part that runs as root. It asks for your password each time.
- `src/battery-care-guard` runs as root in the background. On some laptops, one bad battery reading makes UPower report a very low charge until it restarts, which can shut the computer down. The guard compares UPower with the kernel's reading every 5 seconds and restarts UPower if they disagree twice in a row by more than 5 points. To see what it has done: `journalctl -u battery-care-guard`
- `tests/` runs against fake laptops and never touches your system: `python3 tests/test_battery_care.py`

## License

GPL-2.0-only. See `LICENSE`. The driver in `driver/` is from the Linux kernel, by Nicolas Boichat, Henrik Rydberg and others.
