using System;
using System.Collections.Generic;
using System.Globalization;
using BatteryCare;

static class Tests
{
    static int failed, passed;
    static readonly DateTime T = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    static void Is(string what, object got, object want)
    {
        if (Equals(got, want)) { passed++; return; }
        failed++;
        Console.WriteLine("FAIL " + what + ": got " + got + ", wanted " + want);
    }

    static Reading R(double minutes, double percent, long mw = -10000, bool plugged = false)
    {
        return new Reading { Time = T.AddMinutes(minutes), Full = 40000, Remaining = (long)(400 * percent),
            Milliwatts = mw, PluggedIn = plugged, Charging = mw > 0 };
    }

    static int Main()
    {
        // The real values read from the Surface.
        Reading real = new Reading { Time = T, Full = 40840, Remaining = 31180, Milliwatts = 0, PluggedIn = true };
        Is("percent", real.Percent.ToString("0.0", CultureInfo.InvariantCulture), "76.3");

        CultureInfo.CurrentCulture = new CultureInfo("de-DE");   // decimal commas must not break the CSV
        Is("csv", R(0, 50.5).ToCsv(), "2026-12-27T12:00:00Z,50.5,20200,40000,-10000,0,0");
        Is("csv round trip", Reading.FromCsv(real.ToCsv()).ToCsv(), real.ToCsv());
        Is("csv keeps UTC", Reading.FromCsv(real.ToCsv()).Time, T);
        foreach (string bad in new[] { null, "", Reading.CsvHeader, "2026-12-27T12:00:00Z,50", "x,1,2,3,4,5,6" })
            Is("bad csv line", Reading.FromCsv(bad), null);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        ReadingFilter f = new ReadingFilter();
        Is("good reading", f.Check(R(0, 75)), null);
        Is("glitch ignored", f.Check(R(0.1, 8)) != null, true);
        Is("back to normal", f.Check(R(0.2, 75)), null);
        Is("jump 1", f.Check(R(0.3, 40)) != null, true);
        Is("jump 2", f.Check(R(0.4, 40)) != null, true);
        Is("lasting jump believed", f.Check(R(0.5, 40)), null);
        Is("change after a long gap", f.Check(R(60, 80)), null);
        Is("full of 0", f.Check(new Reading { Time = T, Full = 0 }) != null, true);
        Is("negative charge", f.Check(new Reading { Time = T, Full = 40000, Remaining = -1 }) != null, true);
        Is("unknown charge", f.Check(new Reading { Time = T, Full = 40000, Remaining = 4294967295 }) != null, true);
        Is("unknown power", f.Check(new Reading { Time = T, Full = 40000, Remaining = 20000, Milliwatts = -2147483648 }) != null, true);

        UnplugAlert a = new UnplugAlert();
        Is("off", a.Check(R(0, 90, 0, true), 0), false);
        Is("on battery", a.Check(R(0, 90), 75), false);
        Is("below", a.Check(R(0, 74, 5000, true), 75), false);
        Is("reached", a.Check(R(1, 75, 5000, true), 75), true);
        Is("not again yet", a.Check(R(5, 76, 5000, true), 75), false);
        Is("second", a.Check(R(11, 78, 5000, true), 75), true);
        Is("third", a.Check(R(21, 80, 0, true), 75), true);
        Is("then quiet", a.Check(R(60, 80, 0, true), 75), false);
        Is("unplugged", a.Check(R(61, 80), 75), false);
        Is("starts again", a.Check(R(62, 80, 0, true), 75), true);

        List<List<Reading>> parts = Core.Segments(new[] { R(0, 50), R(1, 50), R(30, 45), R(20, 1), R(31, 45) }, 5);
        Is("gap splits the line", parts.Count, 2);
        Is("clock going back is skipped", parts[1].Count, 2);
        Is("no readings", Core.Segments(new Reading[0], 5).Count, 0);

        Reading[] use = { R(0, 60, -90000), R(40, 52, 0, true), R(41, 52, -8000), R(42, 51, -10000), R(43, 50, -12000) };
        Is("average since unplugging", Core.AverageDrain(use, T.AddMinutes(43), 30), 10000.0);
        Is("too few readings", Core.AverageDrain(new[] { R(0, 60) }, T, 30), 0.0);
        Is("hours left", Core.HoursUntil(R(0, 50), 20, 10000), 1.2);
        Is("already below", Core.HoursUntil(R(0, 10), 20, 10000), 0.0);
        Is("hours text", Core.Hours(1.2), "1 h 12 min");
        Is("minutes text", Core.Hours(0.5), "30 min");

        string xml = "<BatteryReport xmlns=\"http://schemas.microsoft.com/battery/2012\"><Batteries><Battery><Id>x</Id>"
            + "<DesignCapacity>47700</DesignCapacity><FullChargeCapacity>40840</FullChargeCapacity></Battery></Batteries></BatteryReport>";
        Is("original capacity", Core.DesignCapacity(xml), 47700L);
        Is("no original capacity", Core.DesignCapacity("<BatteryReport/>"), 0L);

        string text = Core.Redact(@"at C:\Users\Jane Doe\AppData\x.cs on DESKTOP-AB12 by jane, janet", "jane", "DESKTOP-AB12");
        Is("names removed", text, @"at C:\Users\(user)\AppData\x.cs on (hidden) by (hidden), janet");

        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }
}
