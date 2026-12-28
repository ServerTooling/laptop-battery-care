// The parts that don't touch Windows, so they can be tested on any computer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace BatteryCare
{
    public class Reading
    {
        public DateTime Time;      // UTC
        public long Remaining;     // mWh
        public long Full;          // mWh
        public long Milliwatts;    // above 0 charging, below 0 discharging
        public bool PluggedIn;
        public bool Charging;

        public double Percent
        {
            get { return Full > 0 ? Math.Min(100.0, 100.0 * Remaining / Full) : 0; }
        }

        public string ToCsv()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-ddTHH:mm:ssZ},{1:0.0},{2},{3},{4},{5},{6}",
                Time, Percent, Remaining, Full, Milliwatts, PluggedIn ? 1 : 0, Charging ? 1 : 0);
        }

        public const string CsvHeader = "time_utc,percent,remaining_mwh,full_mwh,milliwatts,plugged_in,charging";

        public static Reading FromCsv(string line)
        {
            string[] p = (line ?? "").Split(',');
            DateTime time; long remaining, full, mw;
            if (p.Length != 7
                || !DateTime.TryParseExact(p[0], "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time)
                || !long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out remaining)
                || !long.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out full)
                || !long.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out mw))
                return null;
            return new Reading { Time = time, Remaining = remaining, Full = full, Milliwatts = mw,
                PluggedIn = p[5] == "1", Charging = p[6] == "1" };
        }
    }

    // One garbled reading must never reach the graphs, the alert or the log.
    public class ReadingFilter
    {
        private Reading last;
        private Reading held;
        private int heldCount;

        // Returns null when the reading is good, otherwise why it was ignored.
        public string Check(Reading r)
        {
            if (r.Full < 1000 || r.Full > 500000) return "full charge is impossible: " + r.Full + " mWh";
            if (r.Remaining < 0 || r.Remaining > r.Full * 1.2) return "charge is impossible: " + r.Remaining + " of " + r.Full + " mWh";
            if (Math.Abs(r.Milliwatts) > 200000) return "power is impossible: " + r.Milliwatts + " mW";
            if (last != null && (r.Time - last.Time).TotalSeconds < 120 && Math.Abs(r.Percent - last.Percent) > 10)
            {
                // A real change stays; a glitch does not. Believe it on the third reading that agrees.
                heldCount = held != null && Math.Abs(held.Percent - r.Percent) < 3 ? heldCount + 1 : 1;
                held = r;
                if (heldCount < 3)
                    return string.Format(CultureInfo.InvariantCulture, "jumped from {0:0.0}% to {1:0.0}%", last.Percent, r.Percent);
            }
            held = null;
            heldCount = 0;
            last = r;
            return null;
        }
    }

    // Reminds up to three times, ten minutes apart, each time the battery is charged past the level.
    public class UnplugAlert
    {
        private int sent;
        private DateTime lastSent;

        public bool Check(Reading r, int level)
        {
            if (level <= 0 || !r.PluggedIn || r.Percent < level - 3) { sent = 0; return false; }
            if (r.Percent < level || sent >= 3) return false;
            if (sent > 0 && (r.Time - lastSent).TotalMinutes < 10) return false;
            sent++;
            lastSent = r.Time;
            return true;
        }
    }

    public static class Core
    {
        // Splits readings wherever the app wasn't running, so a graph shows a gap and not a made-up line.
        public static List<List<Reading>> Segments(IEnumerable<Reading> readings, double maxGapMinutes)
        {
            List<List<Reading>> all = new List<List<Reading>>();
            Reading previous = null;
            foreach (Reading r in readings)
            {
                double gap = previous == null ? double.MaxValue : (r.Time - previous.Time).TotalMinutes;
                if (gap < 0) continue;   // the clock was set back
                if (gap > maxGapMinutes) all.Add(new List<Reading>());
                all[all.Count - 1].Add(r);
                previous = r;
            }
            return all;
        }

        // Average use on battery over the last `minutes`, or 0 if there isn't enough to go on.
        public static double AverageDrain(IList<Reading> readings, DateTime now, double minutes)
        {
            double sum = 0; int n = 0;
            for (int i = readings.Count - 1; i >= 0 && (now - readings[i].Time).TotalMinutes <= minutes; i--)
            {
                if (readings[i].PluggedIn) break;
                if (readings[i].Milliwatts < 0) { sum -= readings[i].Milliwatts; n++; }
            }
            return n >= 3 ? sum / n : 0;
        }

        public static double HoursUntil(Reading r, double level, double drainMilliwatts)
        {
            if (drainMilliwatts <= 0) return 0;
            return Math.Max(0, r.Remaining - r.Full * level / 100.0) / drainMilliwatts;
        }

        public static string Hours(double hours)
        {
            int minutes = (int)Math.Round(hours * 60);
            return minutes < 60 ? minutes + " min" : (minutes / 60) + " h " + (minutes % 60) + " min";
        }

        // The design capacity (mWh) from `powercfg /batteryreport /xml`, or 0.
        public static long DesignCapacity(string xml)
        {
            XmlDocument doc = new XmlDocument();
            doc.XmlResolver = null;
            doc.LoadXml(xml);
            XmlNode node = doc.SelectSingleNode("//*[local-name()='Battery']/*[local-name()='DesignCapacity']");
            long value;
            return node != null && long.TryParse(node.InnerText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        // Takes names out of text that will be shared.
        public static string Redact(string text, string user, string computer)
        {
            text = Regex.Replace(text, @"(?i)([a-z]:\\users\\)[^\\\r\n]+", "$1(user)");
            foreach (string name in new[] { user, computer })
                if (!string.IsNullOrEmpty(name) && name.Length > 1)
                    text = Regex.Replace(text, @"(?i)(?<!\w)" + Regex.Escape(name) + @"(?!\w)", "(hidden)");
            return text;
        }
    }
}
