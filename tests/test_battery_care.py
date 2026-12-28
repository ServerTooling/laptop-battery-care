"""Runs against fake laptops in a temporary folder. Never touches the real system."""
import os, subprocess, sys, tempfile, unittest
SRC = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src")
sys.path.insert(0, SRC); sys.dont_write_bytecode = True
import battery_care as m

THINKPAD = dict(type="Battery", present=1, status="Discharging", capacity=60, energy_now=30000000, energy_full=50000000,
                energy_full_design=57000000, power_now=10000000, voltage_now=11500000, cycle_count=120,
                charge_control_start_threshold=0, charge_control_end_threshold=100)
MAC = dict(type="Battery", present=1, status="Charging", capacity=70, charge_now=4655000, charge_full=6650000,
           charge_full_design=6400000, current_now=2000000, voltage_now=12000000, temp=275)
CONF = "[UPower]\nUsePercentageForPolicy=true\nPercentageLow=20.0\nPercentageCritical=5.0\nPercentageAction=2.0\nCriticalPowerAction=HybridSleep\n"


class Fake(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(); self.root = self.tmp.name
        self.sup = self.root + "/sys/class/power_supply"
        for d in ("run", "etc/UPower", "bin"):
            os.makedirs(f"{self.root}/{d}")
        os.makedirs(self.sup)
        self.write("etc/UPower/UPower.conf", CONF)
        self.write("bin/systemctl", f"#!/bin/sh\n[ ! -e {self.root}/fail ]\n"); os.chmod(self.root + "/bin/systemctl", 0o755)

    def tearDown(self):
        self.tmp.cleanup()

    def write(self, path, text):
        with open(f"{self.root}/{path}", "w") as f:
            f.write(str(text))

    def read(self, path):
        with open(f"{self.root}/{path}") as f:
            return f.read().strip()

    def supply(self, name, **files):
        os.makedirs(f"{self.sup}/{name}", exist_ok=True)
        for k, v in files.items():
            self.write(f"sys/class/power_supply/{name}/{k}", v)

    def run_helper(self, *args):
        env = dict(os.environ, BATTERY_CARE_TEST_ROOT=self.root)
        p = subprocess.run([SRC + "/battery-care-helper", *args], env=env, capture_output=True, text=True)
        return p.returncode, p.stdout.strip(), p.stderr.strip()


class Readings(Fake):
    def test_energy_laptop(self):
        self.supply("BAT1", **THINKPAD); self.supply("AC", type="Mains", online=0)
        b = m.read_battery(self.sup)
        self.assertEqual((b["name"], b["unit"], b["percent"], b["watts"], b["plugged"]), ("BAT1", "Wh", 60, 10, False))
        self.assertAlmostEqual(m.time_left(b), 3); self.assertAlmostEqual(m.time_left(b, None, 20), 2)

    def test_charge_laptop(self):
        self.supply("BAT0", **MAC); self.supply("ADP1", type="Mains", online=1)
        b = m.read_battery(self.sup)
        self.assertEqual((b["unit"], b["watts"], b["plugged"], b["temp"]), ("mAh", 24, True, 27.5))
        self.assertAlmostEqual(m.time_left(b, 80), 0.3325)

    def test_usb_c_charger(self):
        self.supply("BAT0", **THINKPAD); self.supply("ucsi1", type="USB", online=0); self.supply("ucsi2", type="USB", online=1)
        self.assertTrue(m.plugged_in(self.sup))

    def test_ignores_mouse_and_empty_slot(self):
        self.supply("A_mouse", type="Battery", scope="Device", capacity=5)
        self.supply("BAT0", type="Battery", present=0); self.supply("BAT1", **THINKPAD)
        self.assertEqual(m.read_battery(self.sup)["name"], "BAT1")

    def test_minimal_and_none(self):
        self.assertIsNone(m.read_battery(self.sup))
        self.supply("BAT0", type="Battery", capacity=55)
        b = m.read_battery(self.sup)
        self.assertEqual((b["percent"], b["health"], b["plugged"], m.time_left(b)), (55, None, None, None))

    def test_shutdown_level_order(self):
        conf = self.root + "/etc/UPower/UPower.conf"
        self.assertEqual(m.shutdown_level(conf), 2)
        os.makedirs(conf + ".d"); self.write("etc/UPower/UPower.conf.d/90-x.conf", "[UPower]\nPercentageAction=15\n")
        self.assertEqual(m.shutdown_level(conf), 15)

    def test_verdict(self):
        b = dict(status="Charging", plugged=True, percent=70, watts=20)
        v = lambda limit=80, held=0, **k: m.limit_verdict({**b, **k}, limit, held)[1]
        self.assertEqual(v(), "Charging"); self.assertEqual(v(percent=90), "Limit is not being obeyed")
        self.assertEqual(v(percent=80, watts=0, status="Not charging"), "Holding at the limit")
        self.assertEqual(v(held=700, percent=80, watts=0, status="Not charging"), "Limit is working")

    def test_history_gaps(self):
        self.assertEqual(m.split_history([(0, 1, 1), (9000, 2, 1), (9001, 0, 0), (9002, 3, 1)]), [[(0, 1)], [(9000, 2)], [(9002, 3)]])


    def test_hides_false_charge(self):
        pts = [(0, 30, 2), (30, 29.7, 2), (45, 100, 2), (46, 3, 4), (600, 5, 1), (3000, 0, 0), (3000, 74, 2), (3030, 73.9, 2)]
        good, hidden = m.clean_charge(pts, [(10, 1), (900, 45), (5000, 2)])
        self.assertEqual([p[1] for p in good if p[2]], [30, 29.7, 45, 74, 73.9]); self.assertEqual(hidden, [(45, 3000)])

    def test_keeps_real_changes(self):
        pts = [(0, 90, 2), (30, 89, 2), (4000, 40, 2), (4030, 41, 1)]      # slept in between
        self.assertEqual(m.clean_charge(pts), (pts, []))

    def test_power_average_skips_false_zero(self):
        self.assertEqual(m.smooth_power([(0, 10, 2), (10, 0, 2), (20, 20, 2), (700, 0, 4)], 600), [[(10, 15), (700, 0)]])

class Limit(Fake):
    P = "sys/class/power_supply/BAT0/charge_control_"

    def test_set_read_restore(self):
        self.supply("BAT0", **THINKPAD)
        self.assertEqual(self.run_helper("set-limit", "80")[:2], (0, "LIMIT=80"))
        self.assertEqual(self.run_helper("read-limit")[1], "LIMIT=80")
        self.write(self.P + "end_threshold", 100)      # as after a reboot
        self.assertEqual(self.run_helper("restore-limit")[1], "LIMIT=80"); self.assertEqual(self.read(self.P + "end_threshold"), "80")

    def test_moves_start_level(self):
        self.supply("BAT0", **{**THINKPAD, "charge_control_start_threshold": 95})
        self.assertEqual(self.run_helper("set-limit", "60")[0], 0); self.assertEqual(self.read(self.P + "start_threshold"), "55")

    def test_rejected_by_laptop(self):
        self.supply("BAT0", **THINKPAD); os.chmod(f"{self.root}/{self.P}end_threshold", 0o444)
        code, _out, err = self.run_helper("set-limit", "70")
        self.assertEqual(code, 1); self.assertIn("does not accept", err); self.assertFalse(os.path.exists(self.root + "/etc/battery-care.conf"))

    def test_unsupported_and_bad_values(self):
        self.supply("BAT0", **MAC); self.assertIn("no charge limit", self.run_helper("set-limit", "80")[2])
        for v in ("49", "101", "080", "abc", "-5", "80;x", ""):
            self.assertEqual(self.run_helper("set-limit", v)[0], 1, v)
        self.assertEqual(self.run_helper("restore-limit")[0], 0)


class Shutdown(Fake):
    def setUp(self):
        super().setUp(); self.supply("BAT0", **THINKPAD); self.supply("AC", type="Mains", online=0)

    def test_old_upower_edits_file(self):
        self.assertEqual(self.run_helper("set-shutdown", "15")[1], "SHUTDOWN=15")
        text = self.read("etc/UPower/UPower.conf")
        for line in ("PercentageLow=25", "PercentageCritical=20", "PercentageAction=15", "CriticalPowerAction=PowerOff"):
            self.assertIn(line, text.splitlines())

    def test_new_upower_leaves_main_file(self):
        os.makedirs(self.root + "/etc/UPower/UPower.conf.d")
        self.assertEqual(self.run_helper("set-shutdown", "10")[0], 0); self.assertEqual(self.read("etc/UPower/UPower.conf"), CONF.strip())
        self.assertEqual(m.shutdown_level(self.root + "/etc/UPower/UPower.conf"), 10)
        self.write("fail", ""); self.assertEqual(self.run_helper("set-shutdown", "30")[0], 1)
        self.assertEqual(m.shutdown_level(self.root + "/etc/UPower/UPower.conf"), 10)

    def test_refuses_immediate_shutdown(self):
        self.supply("BAT0", capacity=24); self.assertIn("Plug in first", self.run_helper("set-shutdown", "20")[2])
        self.supply("AC", online=1); self.assertEqual(self.run_helper("set-shutdown", "20")[0], 0)

    def test_restart_failure_and_bad_layout(self):
        self.write("fail", ""); self.assertEqual(self.run_helper("set-shutdown", "15")[0], 1)
        self.assertEqual(self.read("etc/UPower/UPower.conf"), CONF.strip()); os.remove(self.root + "/fail")
        self.write("etc/UPower/UPower.conf", "[UPower]\n"); self.assertIn("unexpected layout", self.run_helper("set-shutdown", "15")[2])


class Guard(Fake):
    """A fake UPower: busctl prints upower.txt, and restarting it copies after.txt over that."""
    def go(self, says, after, seconds=1.5, **battery):
        self.supply("BAT0", **{**MAC, **battery}); self.write("upower.txt", says); self.write("after.txt", after)
        self.write("bin/busctl", f'#!/bin/sh\necho "d $(cat {self.root}/upower.txt)"\n')
        self.write("bin/systemctl", f'#!/bin/sh\necho x >> {self.root}/restarts\ncp {self.root}/after.txt {self.root}/upower.txt\n')
        for f in ("busctl", "systemctl"):
            os.chmod(f"{self.root}/bin/{f}", 0o755)
        p = subprocess.Popen([SRC + "/battery-care-guard"], env=dict(os.environ, BATTERY_CARE_TEST_ROOT=self.root),
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, start_new_session=True)
        try:
            p.wait(seconds)
        except subprocess.TimeoutExpired:
            os.killpg(p.pid, 15)
        out = p.communicate()[0]
        return (len(self.read("restarts").split()) if os.path.exists(self.root + "/restarts") else 0), out

    def test_fixes_wrong_level(self):
        n, out = self.go("7.24", "70.0"); self.assertEqual(n, 1, out); self.assertIn("now agrees: 70%", out)

    def test_leaves_good_level_alone(self):
        self.assertEqual(self.go("70.2", "70.2")[0], 0); self.assertEqual(self.go("66", "66")[0], 0)

    def test_does_not_loop(self):
        n, out = self.go("7", "7"); self.assertEqual(n, 1, out); self.assertIn("Waiting", out)

    def test_ignores_bad_kernel_reading(self):
        self.assertEqual(self.go("70", "70", charge_now=64239000)[0], 0)

    def test_full_battery_and_low_battery(self):
        self.assertEqual(self.go("100", "100", charge_now=6900000)[0], 0); self.assertEqual(self.go("12", "12", charge_now=800000)[0], 0)


if __name__ == "__main__":
    unittest.main()
