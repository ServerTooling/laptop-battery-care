// Everything that reads from or changes Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BatteryCare
{
    public static class Battery
    {
        private static ManagementObject First(string scope, string query)
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                foreach (ManagementObject o in s.Get()) return o;
            throw new InvalidOperationException("Windows returned nothing for: " + query);
        }

        private static long Number(ManagementObject o, string name)
        {
            return Convert.ToInt64(o[name], CultureInfo.InvariantCulture);
        }

        public static Reading Read()
        {
            using (ManagementObject s = First(@"root\wmi", "SELECT * FROM BatteryStatus"))
            using (ManagementObject f = First(@"root\wmi", "SELECT * FROM BatteryFullChargedCapacity"))
            {
                bool charging = (bool)s["Charging"];
                long rate = charging ? Number(s, "ChargeRate") : -Number(s, "DischargeRate");
                return new Reading { Time = DateTime.UtcNow, Remaining = Number(s, "RemainingCapacity"),
                    Full = Number(f, "FullChargedCapacity"), Milliwatts = rate,
                    PluggedIn = (bool)s["PowerOnline"], Charging = charging };
            }
        }

        public static long Cycles()
        {
            using (ManagementObject o = First(@"root\wmi", "SELECT * FROM BatteryCycleCount")) return Number(o, "CycleCount");
        }

        public static string Model()
        {
            using (ManagementObject o = First(@"root\cimv2", "SELECT Model FROM Win32_ComputerSystem")) return Convert.ToString(o["Model"]);
        }

        // Windows' report also holds the computer name and serial number, so it is deleted straight away.
        public static long DesignCapacity()
        {
            string file = Path.Combine(Path.GetTempPath(), "battery-care-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                    "/batteryreport /xml /output \"" + file + "\"");
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                using (Process p = Process.Start(info))
                {
                    if (!p.WaitForExit(30000)) { p.Kill(); throw new TimeoutException("the battery report took too long"); }
                    if (p.ExitCode != 0) throw new InvalidOperationException("the battery report failed with code " + p.ExitCode);
                }
                return Core.DesignCapacity(File.ReadAllText(file));
            }
            finally { File.Delete(file); }
        }
    }

    public class PowerLevels
    {
        public Guid Plan;
        public uint Low, Critical, Action;   // Action: 0 nothing, 1 sleep, 2 hibernate, 3 shut down

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", Plan, Low, Critical, Action);
        }

        public static PowerLevels Parse(string text)
        {
            string[] p = (text ?? "").Split(',');
            Guid plan; uint low, critical, action;
            if (p.Length != 4 || !Guid.TryParse(p[0], out plan) || !uint.TryParse(p[1], out low)
                || !uint.TryParse(p[2], out critical) || !uint.TryParse(p[3], out action)) return null;
            return new PowerLevels { Plan = plan, Low = low, Critical = critical, Action = action };
        }
    }

    // Windows' own low-battery settings, for when running on battery. Windows acts on them itself.
    public static class PowerPlan
    {
        private static Guid Battery = new Guid("e73a048d-bf27-4f12-9731-8b2076e8891f");
        private static Guid LowLevel = new Guid("8183ba9a-e910-48da-8769-14ae6dc1170a");
        private static Guid CriticalLevel = new Guid("9a66d8d7-4ff7-4ef9-b5a2-5a326ca2a469");
        private static Guid CriticalAction = new Guid("637ea02f-bbcb-4015-8e2c-a1c7b9c0b546");

        [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

        private static void Need(uint code, string what)
        {
            if (code != 0) throw new InvalidOperationException("Windows refused to " + what + " (error " + code + ")");
        }

        private static uint ReadOne(Guid plan, Guid setting)
        {
            uint value;
            Need(PowerReadDCValueIndex(IntPtr.Zero, ref plan, ref Battery, ref setting, out value), "read a battery setting");
            return value;
        }

        private static void WriteOne(Guid plan, Guid setting, uint value)
        {
            Need(PowerWriteDCValueIndex(IntPtr.Zero, ref plan, ref Battery, ref setting, value), "change a battery setting");
        }

        public static Guid ActivePlan()
        {
            IntPtr p;
            Need(PowerGetActiveScheme(IntPtr.Zero, out p), "name the active power plan");
            try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
            finally { LocalFree(p); }
        }

        public static PowerLevels Read(Guid plan)
        {
            return new PowerLevels { Plan = plan, Low = ReadOne(plan, LowLevel),
                Critical = ReadOne(plan, CriticalLevel), Action = ReadOne(plan, CriticalAction) };
        }

        // Writes, reads back, and puts the old values back if they didn't all take.
        public static void Write(PowerLevels wanted)
        {
            PowerLevels before = Read(wanted.Plan);
            try
            {
                WriteAll(wanted);
                if (Read(wanted.Plan).ToString() != wanted.ToString())
                    throw new InvalidOperationException("Windows did not keep the new battery settings");
            }
            catch
            {
                try { WriteAll(before); } catch (Exception e) { Store.Log("could not restore the earlier settings: " + e.Message); }
                throw;
            }
        }

        private static void WriteAll(PowerLevels v)
        {
            WriteOne(v.Plan, LowLevel, v.Low);
            WriteOne(v.Plan, CriticalLevel, v.Critical);
            WriteOne(v.Plan, CriticalAction, v.Action);
            // Windows applies changed values when the plan is made active again.
            Guid active = ActivePlan();
            if (active == v.Plan) Need(PowerSetActiveScheme(IntPtr.Zero, ref active), "apply the battery settings");
        }
    }

    // Files in %LOCALAPPDATA%\BatteryCare. Nothing is ever sent anywhere.
    public static class Store
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryCare");
        private static readonly string Readings = Path.Combine(Folder, "readings.csv");
        private static readonly string Events = Path.Combine(Folder, "events.log");
        private static readonly string Settings = Path.Combine(Folder, "settings.txt");
        private static readonly object gate = new object();

        public static void Log(string text)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Folder);
                    if (File.Exists(Events) && new FileInfo(Events).Length > 1000000)
                    {
                        File.Delete(Events + ".old");
                        File.Move(Events, Events + ".old");
                    }
                    File.AppendAllText(Events, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture)
                        + text.Replace("\r", "").Replace("\n", " | ") + Environment.NewLine);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static void Append(Reading r)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Folder);
                if (!File.Exists(Readings)) File.WriteAllText(Readings, Reading.CsvHeader + Environment.NewLine);
                File.AppendAllText(Readings, r.ToCsv() + Environment.NewLine);
            }
        }

        public static List<Reading> Load(DateTime since)
        {
            List<Reading> all = new List<Reading>();
            lock (gate)
                if (File.Exists(Readings))
                    foreach (string line in File.ReadLines(Readings))
                    {
                        Reading r = Reading.FromCsv(line);
                        if (r != null && r.Time >= since) all.Add(r);
                    }
            return all;
        }

        public static List<string> LastEvents(int count)
        {
            lock (gate)
            {
                if (!File.Exists(Events)) return new List<string>();
                List<string> lines = new List<string>(File.ReadAllLines(Events));
                return lines.GetRange(Math.Max(0, lines.Count - count), Math.Min(count, lines.Count));
            }
        }

        private static Dictionary<string, string> LoadSettings()
        {
            Dictionary<string, string> all = new Dictionary<string, string>();
            if (File.Exists(Settings))
                foreach (string line in File.ReadAllLines(Settings))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) all[line.Substring(0, i)] = line.Substring(i + 1);
                }
            return all;
        }

        public static string Get(string name)
        {
            string value;
            lock (gate) return LoadSettings().TryGetValue(name, out value) ? value : null;
        }

        public static void Set(string name, string value)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Folder);
                Dictionary<string, string> all = LoadSettings();
                if (value == null) all.Remove(name); else all[name] = value;
                StringBuilder text = new StringBuilder();
                foreach (KeyValuePair<string, string> p in all) text.AppendLine(p.Key + "=" + p.Value);
                string temp = Settings + ".new";
                File.WriteAllText(temp, text.ToString());
                if (File.Exists(Settings)) File.Replace(temp, Settings, null); else File.Move(temp, Settings);
            }
        }
    }

    public static class Startup
    {
        private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool Enabled
        {
            get { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue("BatteryCare") != null; }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                    if (value) k.SetValue("BatteryCare", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue("BatteryCare", false);
            }
        }

        public static string WindowsBuild()
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                return k == null ? "?" : k.GetValue("CurrentBuild") + "." + k.GetValue("UBR");
        }
    }
}
