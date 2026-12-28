#!/usr/bin/python3
# SPDX-License-Identifier: GPL-2.0-only
"""Battery Care: battery stats, history, charge limit and shutdown level for Linux laptops."""
import csv, glob, json, math, os, subprocess, sys, time
import gi
gi.require_version("Gtk", "4.0"); gi.require_version("Adw", "1"); gi.require_version("Gsk", "4.0")
from gi.repository import Adw, Gdk, Gio, GLib, Graphene, Gsk, Gtk, Pango

APP_ID = "local.BatteryCare"
HERE = os.path.dirname(os.path.realpath(__file__))
ROOT = os.environ.get("BATTERY_CARE_TEST_ROOT", "")   # the tests point this at a fake system
HELPER = os.path.join(HERE, "battery-care-helper")
DATA = os.path.join(GLib.get_user_data_dir(), "battery-care-data")
STATE = os.path.join(DATA, "limit.json")
LOG = os.path.join(DATA, "readings.csv")
SUPPLY = ROOT + "/sys/class/power_supply"
SMC = ROOT + "/sys/devices/platform/applesmc.768"
UPOWER = ROOT + "/etc/UPower/UPower.conf"
SLACK = 4            # percent either side of the limit that counts as "at the limit"
IDLE_WATTS = 0.7     # below this the battery is neither charging nor draining
GAP = 2 * 3600       # seconds without a reading before a graph line is broken
HOLD_SECONDS = 600   # how long it must sit at the limit before we call it working


def read_file(*path):
    try:
        with open(os.path.join(*path)) as f:
            return f.read().strip()
    except (OSError, UnicodeDecodeError):
        return None


def supplies(root):
    """Power supplies that belong to the computer, not to a mouse or headset."""
    return [d for d in sorted(glob.glob(root + "/*")) if read_file(d, "scope") != "Device"]


def find_battery(root=None):
    for d in supplies(root or SUPPLY):
        if read_file(d, "type") == "Battery" and read_file(d, "present") != "0":
            return d
    return None


def plugged_in(root=None):
    found = [read_file(d, "online") for d in supplies(root or SUPPLY)
             if (read_file(d, "type") or "").startswith(("Mains", "USB"))]
    return "1" in found if any(v is not None for v in found) else None


def read_battery(root=None):
    """Current readings in friendly units, or None when there is no battery.

    Laptops report either charge (mAh, mA) or energy (Wh, W); `unit` says which.
    `rate` uses the matching unit, so now / rate is always hours.
    """
    base = find_battery(root)
    if not base:
        return None

    def num(name, scale):
        try:
            return int(read_file(base, name)) / scale
        except (TypeError, ValueError):
            return None

    volts, amps, watts = num("voltage_now", 1e6), num("current_now", 1e6), num("power_now", 1e6)
    amps, watts = (abs(x) if x is not None else None for x in (amps, watts))
    if watts is None and None not in (volts, amps):
        watts = volts * amps
    if amps is None and watts is not None and volts:
        amps = watts / volts
    if num("charge_full", 1):
        unit, rate = "mAh", amps * 1000 if amps is not None else None
        now, full, design = (num(n, 1e3) for n in ("charge_now", "charge_full", "charge_full_design"))
    else:
        unit, rate = "Wh", watts
        now, full, design = (num(n, 1e6) for n in ("energy_now", "energy_full", "energy_full_design"))
    percent = 100 * now / full if now is not None and full else num("capacity", 1)
    if percent is None:
        return None
    return {
        "name": os.path.basename(base), "status": read_file(base, "status") or "Unknown", "plugged": plugged_in(root),
        "percent": max(0.0, min(100.0, percent)), "unit": unit, "rate": rate,
        "now": now, "full": full, "design": design,
        "health": 100 * full / design if full and design else None,
        "cycles": num("cycle_count", 1) or None, "volts": volts,
        "ma": amps * 1000 if amps is not None else None, "watts": watts, "temp": num("temp", 10),
        "maker": read_file(base, "manufacturer"), "model": read_file(base, "model_name"), "tech": read_file(base, "technology"),
    }


def limit_backend(root=None):
    """'kernel' when Linux supports a limit here, 'smc' on Intel Macs, otherwise None."""
    base = find_battery(root)
    if base and os.path.exists(os.path.join(base, "charge_control_end_threshold")):
        return "kernel"
    if base and os.path.exists(os.path.join(SMC, "key_count")):
        return "smc"
    return None


def kernel_limit(root=None):
    try:
        return int(read_file(find_battery(root) or "", "charge_control_end_threshold"))
    except (TypeError, ValueError):
        return None


def shutdown_level(conf=None):
    """Percent at which UPower shuts the computer down (0 if unknown). Later files win."""
    conf, level = conf or UPOWER, 0
    for path in [conf] + sorted(glob.glob(conf + ".d/[0-9][0-9]-*.conf")):
        for line in (read_file(path) or "").splitlines():
            if line.startswith("PercentageAction="):
                try:
                    level = float(line.split("=")[1])
                except ValueError:
                    pass
    return level


def moving(b):
    return (b["watts"] or 0) >= IDLE_WATTS


def time_left(b, limit=None, floor=0):
    """Hours until shutdown at `floor` percent, or until the limit is reached while charging."""
    if not moving(b) or not b["rate"] or not b["full"] or b["now"] is None:
        return None
    if b["status"] == "Discharging":
        return max(0, b["now"] - b["full"] * floor / 100) / b["rate"]
    if b["status"] == "Charging":
        left = b["full"] * min(limit or 100, 100) / 100 - b["now"]
        return left / b["rate"] if left > 0 else None
    return None


def limit_verdict(b, limit, held):
    """(kind, title, explanation) for the charge-limit test."""
    if limit is None:
        return "info", "Limit not known yet", "Press Read limit to check it."
    if limit >= 100:
        return "info", "No limit set", "The battery charges to 100%."
    pct, busy = b["percent"], moving(b)
    if not b["plugged"]:
        if pct > limit - SLACK:
            return "info", "On battery", f"To test the limit, run down below {limit - 10}%, then plug in."
        return "info", "Ready to test", f"Plug in now. Charging should stop near {limit}%."
    if b["status"] == "Charging" and busy:
        if pct > limit + SLACK:
            return "bad", "Limit is not being obeyed", f"Still charging at {pct:.0f}%, past the {limit}% limit."
        return "info", "Charging", f"Should stop near {limit}%."
    if pct > limit + SLACK:
        return "info", "Above the limit", f"Unplug and run down below {limit - 10}% to test it."
    if pct >= limit - SLACK and not busy:
        if held >= HOLD_SECONDS:
            return "good", "Limit is working", f"Plugged in and holding at {pct:.0f}%."
        return "info", "Holding at the limit", "Keep it plugged in for 10 minutes to confirm."
    return "info", "Plugged in", f"The limit is {limit}%."


def split_history(points):
    """Break the line at restarts (state 0) and at gaps with no readings, such as when the PC was off."""
    runs, run = [], []
    for t, v, state in sorted(points, key=lambda p: p[0]):
        if state == 0:
            if run:
                runs.append(run)
            run = []
        else:
            if run and t - run[-1][0] > GAP:
                runs.append(run)
                run = []
            run.append((t, v))
    if run:
        runs.append(run)
    return runs


def clean_charge(points, own=()):
    """Drop charge readings that cannot be true. Returns (points, [(start, end)] hidden spans).

    A battery cannot jump 10 points within two minutes. When UPower's level does, it has
    misjudged the battery's size and stays wrong until it restarts (state 0). `own` holds
    (time, percent) readings from this app's log, used to fill in the hidden spans.
    """
    good, spans, last, since = [], [], None, None
    for t, v, state in sorted(points, key=lambda p: p[0]):
        if state == 0:
            if since is not None:
                spans.append((since, t))
            last = since = None
            good.append((t, v, 0))
        elif since is None:
            if last and t - last[0] <= 120 and abs(v - last[1]) > 10:
                since = t
            else:
                last = (t, v)
                good.append((t, v, state))
    if since is not None:
        spans.append((since, float("inf")))
    good += [(t, v, 1) for t, v in own if any(a <= t < b for a, b in spans)]
    return sorted(good, key=lambda p: p[0]), spans


def smooth_power(points, step):
    """Average power over `step` seconds, skipping the false zero seen when the charger is moved."""
    out = []
    for run in split_history([p for p in points if p[2] not in (1, 2) or p[1] > 0]):
        buckets = {}
        for t, v in run:
            buckets.setdefault(int(t // step), []).append((t, v))
        out.append([(sum(t for t, _ in b) / len(b), sum(v for _, v in b) / len(b)) for _, b in sorted(buckets.items())])
    return out


def own_log(path):
    try:
        with open(path, newline="") as f:
            return [(time.mktime(time.strptime(r["time"], "%Y-%m-%d %H:%M:%S")), float(r["percent"])) for r in csv.DictReader(f)]
    except (OSError, ValueError, KeyError, TypeError):
        return []


def clock(hours):
    m = int(round(hours * 60))
    return f"{m // 60} h {m % 60:02d} min" if m >= 60 else f"{m} min"


def fmt(v, unit="", digits=0):
    return "Not available" if v is None else f"{v:,.{digits}f}{unit}"


def rgba(text):
    c = Gdk.RGBA(); c.parse(text); return c


class Chart(Gtk.Widget):
    """One series on one axis, with a crosshair readout."""
    L, R, T, B = 48, 14, 24, 24

    def __init__(self, unit, fixed_max=None):
        super().__init__(hexpand=True, height_request=190)
        self.unit, self.fixed_max = unit, fixed_max
        self.runs, self.span, self.ref, self.mouse, self.hidden = [], 86400, None, None, []
        motion = Gtk.EventControllerMotion()
        motion.connect("motion", lambda _c, x, _y: self.hover(x))
        motion.connect("leave", lambda _c: self.hover(None))
        self.add_controller(motion)

    def hover(self, x):
        self.mouse = x; self.queue_draw()

    def show_data(self, runs, span, ref=None, hidden=()):
        self.runs, self.span, self.ref, self.hidden = runs, span, ref, hidden
        self.queue_draw()

    def text(self, snap, s, x, y, color, align=0.0, bold=False):
        layout = self.create_pango_layout(s)
        d = Pango.FontDescription.from_string("Sans 9")
        if bold:
            d.set_weight(Pango.Weight.BOLD)
        layout.set_font_description(d)
        w, h = layout.get_pixel_size()
        snap.save(); snap.translate(Graphene.Point().init(x - w * align, y - h / 2))
        snap.append_layout(layout, color); snap.restore()

    @staticmethod
    def line(snap, pts, color, width, dash=None):
        pb = Gsk.PathBuilder()
        pb.move_to(*pts[0])
        for p in pts[1:]:
            pb.line_to(*p)
        stroke = Gsk.Stroke.new(width)
        stroke.set_line_join(Gsk.LineJoin.ROUND)
        if dash:
            stroke.set_dash(dash)
        snap.append_stroke(pb.to_path(), stroke, color)

    def do_snapshot(self, snap):
        w, h = self.get_width(), self.get_height()
        dark = Adw.StyleManager.get_default().get_dark()
        ink, soft, grid, blue, surface = (rgba(c) for c in (
            ("#efefef", "#9c9c9c", "#303030", "#338ced", "#191919") if dark else
            ("#191919", "#666666", "#e7e7e7", "#257de0", "#ffffff")))
        x0, x1, y0, y1 = self.L, w - self.R, h - self.B, self.T
        end = time.time(); start = end - self.span
        # keep the last point before the window so the line enters from the edge
        runs = []
        for r in self.runs:
            before = [p for p in r if p[0] < start]
            inside = [p for p in r if p[0] >= start]
            if inside:
                runs.append(([(start, before[-1][1])] if before else []) + inside)
        pts = [p for r in runs for p in r]
        top = self.fixed_max or 20 * math.ceil(max([p[1] for p in pts] + [1]) / 20)
        X = lambda t: x0 + (t - start) / self.span * (x1 - x0)
        Y = lambda v: y0 - min(v, top) / top * (y0 - y1)
        for a, b in self.hidden:
            a, b = max(a, start), min(b, end)
            if b > a:
                snap.append_color(grid, Graphene.Rect().init(X(a), y1, max(2, X(b) - X(a)), y0 - y1))
        for i in range(5):
            v = top * i / 4
            self.line(snap, [(x0, Y(v)), (x1, Y(v))], grid, 1)
            self.text(snap, f"{v:g}{self.unit}", x0 - 6, Y(v), soft, 1.0)
        for i in range(5):
            t = start + self.span * i / 4
            label = time.strftime("%H:%M" if self.span <= 86400 else "%b %-d", time.localtime(t))
            self.text(snap, label, X(t), h - 9, soft, i / 4)
        if not pts:
            self.text(snap, "No history for this period", (x0 + x1) / 2, (y0 + y1) / 2, soft, 0.5)
            return
        if self.ref is not None:
            self.line(snap, [(x0, Y(self.ref)), (x1, Y(self.ref))], soft, 1, [4, 4])
            self.text(snap, f"Limit {self.ref}%", x0 + 4, Y(self.ref) + 9, soft)
        for r in runs:
            if len(r) == 1:
                r = [r[0], (r[0][0] + self.span / 400, r[0][1])]
            self.line(snap, [(X(t), Y(v)) for t, v in r], blue, 2)
        if self.mouse is not None and x0 <= self.mouse <= x1:
            t, v = min(pts, key=lambda p: abs(X(p[0]) - self.mouse))
            self.line(snap, [(X(t), y0), (X(t), y1)], soft, 1)
            for radius, color in ((6, surface), (4, blue)):
                pb = Gsk.PathBuilder(); pb.add_circle(Graphene.Point().init(X(t), Y(v)), radius)
                snap.append_fill(pb.to_path(), Gsk.FillRule.WINDING, color)
            when = time.strftime("%a %b %-d, %H:%M", time.localtime(t))
            self.text(snap, f"{v:.1f}{self.unit}  {when}", x1, 10, ink, 1.0, True)


class Window(Adw.ApplicationWindow):
    def __init__(self, app):
        super().__init__(application=app, title="Battery Care", default_width=640, default_height=760)
        os.makedirs(DATA, exist_ok=True)
        self.limit, self.limit_time = self.load_limit()
        self.hold_since, self.last_log, self.busy, self.b = None, 0, False, None
        self.proxy = None
        self.backend = limit_backend()
        stack = Adw.ViewStack()
        for name, title, icon, page in (
                ("now", "Overview", "battery-symbolic", self.build_overview()),
                ("history", "History", "document-open-recent-symbolic", self.build_history()),
                ("details", "Details", "utilities-system-monitor-symbolic", self.build_details())):
            stack.add_titled_with_icon(page, name, title, icon)
        self.stack = stack
        header = Adw.HeaderBar(title_widget=Adw.ViewSwitcher(stack=stack, policy=Adw.ViewSwitcherPolicy.WIDE))
        view = Adw.ToolbarView(content=stack); view.add_top_bar(header)
        self.toasts = Adw.ToastOverlay(child=view); self.set_content(self.toasts)
        self.tick(); self.load_history()
        self.timers = [GLib.timeout_add_seconds(5, self.tick), GLib.timeout_add_seconds(60, self.load_history)]
        self.connect("close-request", self.on_close)

    def on_close(self, *_a):
        for t in self.timers:
            GLib.source_remove(t)
        return False

    # ---- pages
    @staticmethod
    def row(group, title):
        r = Adw.ActionRow(title=title); label = Gtk.Label(css_classes=["dim-label"], selectable=True)
        r.add_suffix(label); group.add(r); return label

    def build_overview(self):
        page = Adw.PreferencesPage()
        g = Adw.PreferencesGroup(); page.add(g)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        self.big = Gtk.Label(css_classes=["title-1"]); self.sub = Gtk.Label(css_classes=["dim-label"])
        self.bar = Gtk.ProgressBar(margin_top=6)
        for w in (self.big, self.sub, self.bar):
            box.append(w)
        g.add(box)

        g = Adw.PreferencesGroup(title="Charge limit"); page.add(g)
        self.verdict = Adw.ActionRow(); self.verdict_icon = Gtk.Image()
        self.verdict.add_prefix(self.verdict_icon); g.add(self.verdict)
        self.current = Adw.ActionRow(title="Current limit")
        self.read_btn = Gtk.Button(label="Read limit", valign=Gtk.Align.CENTER)
        self.read_btn.connect("clicked", lambda _b: self.run_helper("read-limit"))
        self.current.add_suffix(self.read_btn); g.add(self.current)
        self.spin = Adw.SpinRow.new_with_range(50, 100, 5)
        self.spin.set_title("New limit"); self.spin.set_subtitle("50 to 100. Use 100 for a full charge.")
        self.spin.set_value(self.limit or 80)
        self.set_btn = Gtk.Button(label="Apply", valign=Gtk.Align.CENTER, css_classes=["suggested-action"])
        self.set_btn.connect("clicked", self.confirm_set)
        self.spin.add_suffix(self.set_btn); g.add(self.spin)
        self.read_btn.set_visible(self.backend == "smc")
        self.current.set_visible(self.backend is not None); self.spin.set_visible(self.backend is not None)

        g = Adw.PreferencesGroup(title="Automatic shutdown"); page.add(g)
        self.off_spin = Adw.SpinRow.new_with_range(5, 40, 5)
        self.off_spin.set_title("Shut down at"); self.off_spin.set_value(shutdown_level() or 20)
        self.off_btn = Gtk.Button(label="Apply", valign=Gtk.Align.CENTER, css_classes=["suggested-action"])
        self.off_btn.connect("clicked", self.confirm_shutdown)
        self.off_spin.add_suffix(self.off_btn); g.add(self.off_spin)

        g = Adw.PreferencesGroup(title="Health"); page.add(g)
        self.health = self.row(g, "Capacity compared with new")
        self.cycles = self.row(g, "Charge cycles")
        self.temp = self.row(g, "Temperature")
        self.power = self.row(g, "Power")
        return page

    def build_history(self):
        page = Adw.PreferencesPage()
        g = Adw.PreferencesGroup(); page.add(g)
        self.range = Adw.ComboRow(title="Period", model=Gtk.StringList.new(["Last 6 hours", "Last 24 hours", "Last 7 days"]))
        self.range.set_selected(1); self.range.connect("notify::selected", lambda *_a: self.load_history()); g.add(self.range)
        g = self.charge_group = Adw.PreferencesGroup(title="Charge"); page.add(g)
        self.charge_chart = Chart("%", 100); g.add(self.charge_chart)
        g = Adw.PreferencesGroup(title="Battery power", description="Average watts flowing in or out of the battery."); page.add(g)
        self.rate_chart = Chart(" W"); g.add(self.rate_chart)
        return page

    def build_details(self):
        page = Adw.PreferencesPage()
        g = Adw.PreferencesGroup(title="Raw readings"); page.add(g)
        self.raw = {k: self.row(g, k) for k in (
            "Status", "Charger", "Charge now", "Full charge", "Design capacity", "Voltage", "Current", "Battery", "Kernel")}
        g = Adw.PreferencesGroup(title="Debugging", description=f"While this window is open, readings are saved every minute to {LOG}")
        page.add(g)
        r = Adw.ActionRow(title="Copy report", subtitle="All readings as text, for sharing or troubleshooting")
        b = Gtk.Button(label="Copy", valign=Gtk.Align.CENTER); b.connect("clicked", self.copy_report)
        r.add_suffix(b); g.add(r)
        r = Adw.ActionRow(title="Log folder", subtitle="Opens as a normal spreadsheet file")
        b = Gtk.Button(label="Open", valign=Gtk.Align.CENTER)
        b.connect("clicked", lambda _b: Gio.AppInfo.launch_default_for_uri(Gio.File.new_for_path(DATA).get_uri(), None))
        r.add_suffix(b); g.add(r)
        return page

    # ---- data
    @staticmethod
    def load_limit():
        try:
            with open(STATE) as f:
                d = json.load(f)
            return int(d["limit"]), float(d["time"])
        except (OSError, ValueError, KeyError, TypeError):
            return None, None

    def save_limit(self, value):
        self.limit, self.limit_time = value, time.time()
        with open(STATE, "w") as f:
            json.dump({"limit": value, "time": self.limit_time}, f)

    def tick(self):
        self.b = b = read_battery()
        if not b:
            self.big.set_label("No battery found"); self.sub.set_label("The battery driver may not be loaded.")
            self.bar.set_fraction(0); self.set_btn.set_sensitive(False); self.off_btn.set_sensitive(False)
            return True
        if self.backend == "kernel":
            self.limit, self.limit_time = kernel_limit(), None
        near = b["plugged"] and self.limit and abs(b["percent"] - self.limit) <= SLACK and not moving(b)
        self.hold_since = (self.hold_since or time.monotonic()) if near else None
        held = time.monotonic() - self.hold_since if self.hold_since else 0
        self.big.set_label(f"{b['percent']:.0f}%"); self.bar.set_fraction(b["percent"] / 100)
        floor = shutdown_level()
        left = time_left(b, self.limit, floor)
        extra = "" if left is None else (f", about {clock(left)} until " + (f"shutdown at {floor:.0f}%" if floor else "empty") if b["status"] == "Discharging" else
                                         f", about {clock(left)} until {self.limit or 100}%")
        self.sub.set_label(b["status"] + extra)
        if self.backend:
            kind, title, text = limit_verdict(b, self.limit, held)
        else:
            kind, title, text = "info", "Not available on this laptop", "Linux has no charge limit control for this model."
        self.verdict.set_title(title); self.verdict.set_subtitle(text)
        self.verdict_icon.set_from_icon_name({"good": "object-select-symbolic", "bad": "dialog-warning-symbolic"}.get(kind, "dialog-information-symbolic"))
        self.verdict_icon.set_css_classes({"good": ["success"], "bad": ["error"]}.get(kind, []))
        checked = f", last checked {time.strftime('%b %-d at %H:%M', time.localtime(self.limit_time))}" if self.limit_time else ""
        self.current.set_subtitle("Unknown" if self.limit is None else f"{self.limit}%{checked}")
        self.set_btn.set_sensitive(not self.busy); self.read_btn.set_sensitive(not self.busy)
        self.off_btn.set_sensitive(not self.busy)
        self.off_spin.set_subtitle(f"Now {floor:.0f}%. Warnings come 10% and 5% earlier." if floor else "Current level unknown")
        self.health.set_label("Not available" if b["health"] is None else f"{b['health']:.0f}%  ({self.amount('full')} of {self.amount('design')})")
        self.cycles.set_label(fmt(b['cycles']))
        self.temp.set_label(fmt(b["temp"], " °C", 1)); self.power.set_label(fmt(b["watts"], " W", 1))
        for k, v in self.raw_values().items():
            self.raw[k].set_label(v)
        if time.time() - self.last_log >= 60:
            self.log()
        return True

    def amount(self, key):
        return fmt(self.b[key], " " + self.b["unit"], 0 if self.b["unit"] == "mAh" else 1)

    def raw_values(self):
        b = self.b
        return {"Status": b["status"], "Charger": {True: "Plugged in", False: "Unplugged"}.get(b["plugged"], "Unknown"),
                "Charge now": self.amount("now"), "Full charge": self.amount("full"),
                "Design capacity": self.amount("design"), "Voltage": fmt(b["volts"], " V", 2),
                "Current": fmt(b["ma"], " mA"),
                "Battery": " ".join(x for x in (b["maker"], b["model"], b["tech"]) if x), "Kernel": os.uname().release}

    def log(self):
        self.last_log, b = time.time(), self.b
        new = not os.path.exists(LOG)
        with open(LOG, "a", newline="") as f:
            w = csv.writer(f)
            if new:
                w.writerow(["time", "percent", "status", "plugged_in", "mA", "volts", "watts", "temp_C", "full", "unit", "cycles", "limit"])
            w.writerow([time.strftime("%Y-%m-%d %H:%M:%S"), f"{b['percent']:.1f}", b["status"], b["plugged"], None if b["ma"] is None else round(b["ma"]), b["volts"],
                        None if b["watts"] is None else round(b["watts"], 2), b["temp"], b["full"], b["unit"], b["cycles"], self.limit])

    @staticmethod
    def upower_device():
        """UPower's record of our battery, matched by its kernel name."""
        name, bus = os.path.basename(find_battery() or ""), "org.freedesktop.UPower"
        def proxy(path, iface):
            return Gio.DBusProxy.new_for_bus_sync(Gio.BusType.SYSTEM, Gio.DBusProxyFlags.NONE, None, bus, path, iface, None)
        up = proxy("/org/freedesktop/UPower", bus)
        for path in up.call_sync("EnumerateDevices", None, Gio.DBusCallFlags.NONE, 3000, None).unpack()[0]:
            dev = proxy(path, bus + ".Device"); native = dev.get_cached_property("NativePath")
            if name and native and os.path.basename(native.unpack()) == name:
                return dev
        return None

    def load_history(self):
        span = (6 * 3600, 86400, 7 * 86400)[self.range.get_selected()]
        try:
            if self.proxy is None:
                self.proxy = self.upower_device()
            if self.proxy is None:
                return True
            for kind, chart in (("charge", self.charge_chart), ("rate", self.rate_chart)):
                # ask for twice the window so the line can start at the left edge
                got = self.proxy.call_sync("GetHistory", GLib.Variant("(suu)", (kind, span * 2, 2000)), Gio.DBusCallFlags.NONE, 3000, None).unpack()[0]
                ref = self.limit if kind == "charge" and self.limit and self.limit < 100 else None
                if kind == "rate":
                    chart.show_data(smooth_power(got, span / 144), span)
                    continue
                good, hidden = clean_charge(got, own_log(LOG))
                chart.show_data(split_history(good), span, ref, hidden)
                note = "Point at the line to see exact values."
                if any(b > time.time() - span for _a, b in hidden):
                    note += " In gray areas the system's reading was wrong, so it is not shown."
                self.charge_group.set_description(note)
        except GLib.Error as e:
            print("history:", e.message, file=sys.stderr)
        return True

    def copy_report(self, _b):
        if not self.b:
            return
        b = self.b
        lines = [f"Battery Care report, {time.strftime('%Y-%m-%d %H:%M')}", f"Percent: {b['percent']:.1f}%", f"Health: {fmt(b['health'], '%', 1)}",
                 f"Cycles: {fmt(b['cycles'])}", f"Temperature: {fmt(b['temp'], ' C', 1)}", f"Power: {fmt(b['watts'], ' W', 1)}",
                 f"Limit: {self.limit}", f"Limit check: {self.verdict.get_title()}. {self.verdict.get_subtitle()}"]
        lines += [f"{k}: {v}" for k, v in self.raw_values().items()]
        self.get_clipboard().set("\n".join(lines)); self.toast("Report copied")

    # ---- limit changes
    def toast(self, text):
        self.toasts.add_toast(Adw.Toast(title=GLib.markup_escape_text(text), timeout=6))

    def confirm_set(self, _b):
        value = int(self.spin.get_value())
        d = Adw.AlertDialog(heading=f"Set the charge limit to {value}%?",
            body=("Save your work first. This briefly swaps the Mac's sensor driver, then puts the normal one back. " if self.backend == "smc" else "")
                 + "You'll be asked for your password.")
        d.add_response("cancel", "Cancel"); d.add_response("set", "Set limit")
        d.set_response_appearance("set", Adw.ResponseAppearance.SUGGESTED); d.set_close_response("cancel")
        d.connect("response", lambda _d, r: self.run_helper("set-limit", str(value)) if r == "set" else None)
        d.present(self)

    def confirm_shutdown(self, _b):
        value = int(self.off_spin.get_value())
        d = Adw.AlertDialog(heading=f"Shut down at {value}%?",
            body=f"On battery, the computer turns off at {value}% and unsaved work is lost. You'll get warnings at {value + 10}% and {value + 5}%. You'll be asked for your password.")
        d.add_response("cancel", "Cancel"); d.add_response("set", "Set level")
        d.set_response_appearance("set", Adw.ResponseAppearance.SUGGESTED); d.set_close_response("cancel")
        d.connect("response", lambda _d, r: self.run_helper("set-shutdown", str(value)) if r == "set" else None)
        d.present(self)

    def run_helper(self, *args):
        if self.busy:
            return
        self.busy = True
        for b in (self.set_btn, self.read_btn, self.off_btn):
            b.set_sensitive(False)
        try:
            p = Gio.Subprocess.new(["pkexec", HELPER, *args], Gio.SubprocessFlags.STDOUT_PIPE | Gio.SubprocessFlags.STDERR_PIPE)
            p.communicate_utf8_async(None, None, self.helper_done)
        except GLib.Error as e:
            self.finish(None, e.message, 1)

    def helper_done(self, p, result):
        try:
            _ok, out, err = p.communicate_utf8_finish(result)
        except GLib.Error as e:
            out, err = "", e.message
        self.finish(out, err, p.get_exit_status() if p.get_if_exited() else 1)

    def finish(self, out, err, code):
        self.busy = False
        values = [l[6:] for l in (out or "").splitlines() if l.startswith("LIMIT=")]
        level = [l[9:] for l in (out or "").splitlines() if l.startswith("SHUTDOWN=")]
        problems = [l[7:] for l in (err or "").splitlines() if l.startswith("ERROR: ")]
        if code == 0 and values and values[-1].isdigit():
            self.save_limit(int(values[-1])); self.hold_since = None
            self.toast(problems[-1] if problems else f"The charge limit is {self.limit}%")
            self.load_history()
        elif code == 0 and level:
            self.toast(f"The computer will shut down at {level[-1]}%")
        elif code == 126:
            self.toast("Cancelled, nothing changed")
        else:
            self.toast(problems[-1] if problems else (err or "Something went wrong").strip().splitlines()[-1])
        self.tick()


class App(Adw.Application):
    def __init__(self):
        super().__init__(application_id=APP_ID)

    def do_activate(self):
        (self.get_active_window() or Window(self)).present()


if __name__ == "__main__":
    sys.exit(App().run(sys.argv))
