using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace BatteryCare
{
    public static class Program
    {
        public const string Version = "0.1.0";

        [STAThread]
        public static void Main(string[] args)
        {
            bool first;
            using (Mutex one = new Mutex(true, @"Local\BatteryCare.App", out first))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (!first)
                {
                    MessageBox.Show("Battery Care is already running. Look for its icon beside the clock.", "Battery Care");
                    return;
                }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Store.Log("ERROR " + e.Exception);
                    MessageBox.Show("Something went wrong: " + e.Exception.Message + "\n\nUse Copy log in the app to report it.", "Battery Care");
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Store.Log("CRASH " + e.ExceptionObject); };
                Store.Log("started, version " + Version);
                Application.Run(new MainForm(Array.IndexOf(args, "--tray") >= 0));
                Store.Log("closed");
            }
        }
    }

    public class MainForm : Form
    {
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly ReadingFilter filter = new ReadingFilter();
        private readonly UnplugAlert alert = new UnplugAlert();
        private readonly Label big = new Label(), state = new Label(), details = new Label(), levels = new Label();
        private readonly Graph charge = new Graph("Charge", "%", 100, r => r.Percent);
        private readonly Graph power = new Graph("Power (charging or in use)", " W", 10, r => Math.Abs(r.Milliwatts) / 1000.0);
        private readonly ComboBox span = new ComboBox(), action = new ComboBox();
        private readonly NumericUpDown level = new NumericUpDown(), alertLevel = new NumericUpDown();
        private readonly CheckBox alertOn = new CheckBox(), startup = new CheckBox();
        private readonly Button undo = new Button();
        private List<Reading> history;
        private Reading latest;
        private DateTime lastSaved = DateTime.MinValue;
        private string lastProblem;
        private int busy;
        private long design, cycles = -1;
        private string model = "?";
        private bool exiting, toldAboutTray, startHidden;

        public MainForm(bool hidden)
        {
            startHidden = hidden;
            Text = "Battery Care";
            Font = new Font("Segoe UI", 10f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(720, 560);
            MinimumSize = new Size(560, 460);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = SystemIcons.Application;
            history = Store.Load(DateTime.UtcNow.AddDays(-7));

            TabControl tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(NowPage());
            tabs.TabPages.Add(HistoryPage());
            tabs.TabPages.Add(SettingsPage());
            Controls.Add(tabs);

            tray.Icon = Icon;
            tray.Text = "Battery Care";
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("Open", null, delegate { Open(); });
            tray.ContextMenuStrip.Items.Add("Exit", null, delegate { exiting = true; Close(); });
            tray.DoubleClick += delegate { Open(); };
            tray.Visible = true;

            IntPtr made = Handle;   // needed for BeginInvoke when starting hidden
            timer.Interval = 5000;
            timer.Tick += delegate { Poll(); };
            timer.Start();
            ShowLevels();
            Poll();
            ThreadPool.QueueUserWorkItem(delegate { LoadFacts(); });
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden) { startHidden = false; value = false; }
            base.SetVisibleCore(value);
        }

        private void Open()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && !exiting)
            {
                e.Cancel = true;
                Hide();
                if (!toldAboutTray) tray.ShowBalloonTip(5000, "Battery Care is still running", "Right-click its icon beside the clock to exit.", ToolTipIcon.Info);
                toldAboutTray = true;
                return;
            }
            timer.Stop();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        // ---- pages ----

        private static TableLayoutPanel Column()
        {
            TableLayoutPanel p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16), AutoScroll = true };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return p;
        }

        private static Label Words(string text)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(3, 3, 3, 8) };
        }

        private static FlowLayoutPanel Row(params Control[] controls)
        {
            FlowLayoutPanel p = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
            foreach (Control c in controls)
            {
                Label l = c as Label;
                if (l != null) { l.AutoSize = true; l.Margin = new Padding(3, 7, 3, 3); }
                p.Controls.Add(c);
            }
            return p;
        }

        private static Button Press(string text, EventHandler click)
        {
            Button b = new Button { Text = text, AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
            b.Click += click;
            return b;
        }

        private TabPage NowPage()
        {
            TabPage page = new TabPage("Now") { UseVisualStyleBackColor = true };
            TableLayoutPanel p = Column();
            big.AutoSize = state.AutoSize = details.AutoSize = true;
            big.Font = new Font("Segoe UI", 36f);
            big.Text = "...";
            details.Margin = new Padding(3, 16, 3, 16);
            Label copied = new Label();
            p.Controls.Add(big);
            p.Controls.Add(state);
            p.Controls.Add(details);
            p.Controls.Add(Row(Press("Copy log", delegate
            {
                Clipboard.SetText(Report());
                copied.Text = "Copied. Paste it into your chat.";
            }), copied));
            page.Controls.Add(p);
            return page;
        }

        private TabPage HistoryPage()
        {
            TabPage page = new TabPage("History") { UseVisualStyleBackColor = true };
            TableLayoutPanel p = Column();
            p.AutoScroll = false;
            span.DropDownStyle = ComboBoxStyle.DropDownList;
            span.Items.AddRange(new object[] { "Last 24 hours", "Last 7 days" });
            span.SelectedIndex = 0;
            span.Width = 160;
            span.SelectedIndexChanged += delegate { DrawGraphs(); };
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            p.Controls.Add(Row(span));
            p.Controls.Add(charge);
            p.Controls.Add(power);
            page.Controls.Add(p);
            return page;
        }

        private TabPage SettingsPage()
        {
            TabPage page = new TabPage("Settings") { UseVisualStyleBackColor = true };
            TableLayoutPanel p = Column();

            level.Minimum = 5; level.Maximum = 40; level.Value = 20; level.Width = 70;
            action.DropDownStyle = ComboBoxStyle.DropDownList;
            action.Items.AddRange(new object[] { "Hibernate (keeps your open work)", "Shut down" });
            action.SelectedIndex = 0;
            action.Width = 270;
            undo.Text = "Undo"; undo.AutoSize = true; undo.Padding = new Padding(6, 2, 6, 2);
            undo.Click += delegate { UndoLevels(); };
            p.Controls.Add(Words("LOW BATTERY\nWindows does this itself when running on battery, even if this app is closed."));
            p.Controls.Add(Row(new Label { Text = "At" }, level, new Label { Text = "%" }, action, Press("Apply", delegate { ApplyLevels(); }), undo));
            levels.AutoSize = true;
            levels.Margin = new Padding(3, 3, 3, 24);
            p.Controls.Add(levels);

            int saved;
            bool on = int.TryParse(Store.Get("alert"), out saved) && saved >= 50 && saved <= 100;
            alertLevel.Minimum = 50; alertLevel.Maximum = 100; alertLevel.Value = on ? saved : 75; alertLevel.Width = 70;
            alertOn.Text = "Remind me to unplug at"; alertOn.AutoSize = true; alertOn.Checked = on; alertOn.Margin = new Padding(3, 6, 3, 3);
            EventHandler changed = delegate
            {
                Store.Set("alert", alertOn.Checked ? ((int)alertLevel.Value).ToString(CultureInfo.InvariantCulture) : null);
                Store.Log("unplug reminder: " + (alertOn.Checked ? alertLevel.Value + "%" : "off"));
            };
            alertOn.CheckedChanged += changed;
            alertLevel.ValueChanged += changed;
            p.Controls.Add(Words("UNPLUG REMINDER\nThis is only a reminder. It does not stop charging, and the app must be running. "
                + "For a real limit, look in the Surface app under Battery & charging."));
            p.Controls.Add(Row(alertOn, alertLevel, new Label { Text = "%" }));

            startup.Text = "Start with Windows, beside the clock"; startup.AutoSize = true; startup.Margin = new Padding(3, 24, 3, 3);
            startup.Checked = Startup.Enabled;
            startup.CheckedChanged += delegate { Startup.Enabled = startup.Checked; Store.Log("start with Windows: " + startup.Checked); };
            p.Controls.Add(startup);
            page.Controls.Add(p);
            return page;
        }

        // ---- readings ----

        private void Poll()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Reading r = null; string problem = null;
                try { r = Battery.Read(); problem = filter.Check(r); }
                catch (Exception e) { problem = "could not read the battery: " + e.Message; }
                Post(delegate { busy = 0; Took(r, problem); });
            });
        }

        private void Post(Action what)
        {
            try { BeginInvoke(what); }
            catch (InvalidOperationException) { }   // the window has closed
        }

        private void Took(Reading r, string problem)
        {
            if (problem != null)
            {
                if (problem != lastProblem) Store.Log("ignored a reading: " + problem);
                lastProblem = problem;
                if (latest == null) state.Text = "Can't read the battery yet. Use Copy log to report this.";
                return;
            }
            lastProblem = null;
            if (latest == null || latest.PluggedIn != r.PluggedIn || latest.Charging != r.Charging)
                Store.Log(string.Format(CultureInfo.InvariantCulture, "{0:0.0}%, {1}, {2}", r.Percent,
                    r.PluggedIn ? "plugged in" : "on battery", r.Charging ? "charging" : "not charging"));
            latest = r;
            if ((r.Time - lastSaved).TotalSeconds >= 60 || r.Time < lastSaved)
            {
                lastSaved = r.Time;
                history.Add(r);
                history.RemoveAll(h => (r.Time - h.Time).TotalDays > 7);
                Store.Append(r);
                DrawGraphs();
            }
            if (alertOn.Checked && alert.Check(r, (int)alertLevel.Value))
            {
                Store.Log("reminded to unplug at " + r.Percent.ToString("0.0", CultureInfo.InvariantCulture) + "%");
                tray.ShowBalloonTip(10000, "Unplug the charger", "The battery is at " + r.Percent.ToString("0") + "%.", ToolTipIcon.Info);
            }
            ShowNow();
        }

        private void ShowNow()
        {
            Reading r = latest;
            if (r == null) return;
            big.Text = r.Percent.ToString("0") + "%";
            tray.Text = "Battery Care: " + big.Text;
            state.Text = r.Charging ? "Charging" : r.PluggedIn ? "Plugged in, not charging" : "On battery";
            double drain = Core.AverageDrain(history, r.Time, 30);
            StringBuilder t = new StringBuilder();
            t.AppendLine("Power: " + (Math.Abs(r.Milliwatts) / 1000.0).ToString("0.0") + " W");
            if (!r.PluggedIn && drain > 0 && action.Tag != null)
                t.AppendLine("Time until " + action.Tag + "%: about " + Core.Hours(Core.HoursUntil(r, (uint)action.Tag, drain)));
            t.AppendLine("Holds: " + (r.Full / 1000.0).ToString("0.0") + " Wh when full");
            if (design > 0)
                t.AppendLine("Health: " + (100.0 * r.Full / design).ToString("0") + "% of its original " + (design / 1000.0).ToString("0.0") + " Wh");
            if (cycles >= 0) t.AppendLine("Charge cycles: " + cycles);
            details.Text = t.ToString();
        }

        private void DrawGraphs()
        {
            double hours = span.SelectedIndex == 1 ? 168 : 24;
            List<Reading> shown = history.FindAll(r => (DateTime.UtcNow - r.Time).TotalHours <= hours);
            charge.Show(shown, hours);
            power.Show(shown, hours);
        }

        private void LoadFacts()
        {
            long d = 0, c = -1; string m = "?";
            try { m = Battery.Model(); } catch (Exception e) { Store.Log("no model: " + e.Message); }
            try { c = Battery.Cycles(); } catch (Exception e) { Store.Log("no cycle count: " + e.Message); }
            try { d = Battery.DesignCapacity(); } catch (Exception e) { Store.Log("no original capacity: " + e.Message); }
            Store.Log("original capacity " + d + " mWh, cycles " + c);
            Post(delegate { design = d; cycles = c; model = m; ShowNow(); });
        }

        // ---- low battery ----

        private static string ActionName(uint a)
        {
            return a == 0 ? "do nothing" : a == 1 ? "sleep" : a == 2 ? "hibernate" : a == 3 ? "shut down" : "action " + a;
        }

        private void ShowLevels()
        {
            undo.Enabled = PowerLevels.Parse(Store.Get("original")) != null;
            try
            {
                PowerLevels now = PowerPlan.Read(PowerPlan.ActivePlan());
                action.Tag = now.Critical;
                levels.Text = "Windows is set to: " + ActionName(now.Action) + " at " + now.Critical + "%, with a warning at " + now.Low + "%.";
                Store.Log("low battery settings " + now);
            }
            catch (Exception e)
            {
                action.Tag = null;
                levels.Text = "Can't read Windows' setting: " + e.Message;
                Store.Log("ERROR reading low battery settings: " + e.Message);
            }
        }

        private void ApplyLevels()
        {
            try
            {
                PowerLevels before = PowerPlan.Read(PowerPlan.ActivePlan());
                PowerLevels original = PowerLevels.Parse(Store.Get("original"));
                if (original != null && original.Plan != before.Plan)
                {
                    MessageBox.Show("Your power plan has changed since the last change. Press Undo first, then try again.", "Battery Care");
                    return;
                }
                uint at = (uint)level.Value;
                if (latest != null && !latest.PluggedIn && latest.Percent <= at + 1)
                {
                    MessageBox.Show("The battery is already at " + latest.Percent.ToString("0") + "%, so Windows would act straight away. Plug in first.", "Battery Care");
                    return;
                }
                if (original == null) Store.Set("original", before.ToString());
                PowerPlan.Write(new PowerLevels { Plan = before.Plan, Low = at + 5, Critical = at, Action = action.SelectedIndex == 0 ? 2u : 3u });
                Store.Log("low battery settings changed");
            }
            catch (Exception e) { Failed(e); }
            ShowLevels();
        }

        private void UndoLevels()
        {
            try
            {
                PowerPlan.Write(PowerLevels.Parse(Store.Get("original")));
                Store.Set("original", null);
                Store.Log("low battery settings put back");
            }
            catch (Exception e) { Failed(e); }
            ShowLevels();
        }

        private static void Failed(Exception e)
        {
            Store.Log("ERROR changing low battery settings: " + e);
            MessageBox.Show("That didn't work: " + e.Message, "Battery Care");
        }

        // ---- log to share ----

        private string Report()
        {
            StringBuilder t = new StringBuilder();
            t.AppendLine("Battery Care " + Program.Version + " on Windows " + Startup.WindowsBuild() + ", " + model);
            t.AppendLine("Screen scale " + (DeviceDpi * 100 / 96) + "%, window " + ClientSize.Width + "x" + ClientSize.Height);
            t.AppendLine("Original capacity " + design + " mWh, cycles " + cycles);
            t.AppendLine(levels.Text);
            t.AppendLine("Undo available: " + undo.Enabled + ", reminder: " + (alertOn.Checked ? alertLevel.Value + "%" : "off"));
            t.AppendLine().AppendLine("LAST READINGS").AppendLine(Reading.CsvHeader);
            foreach (Reading r in history.GetRange(Math.Max(0, history.Count - 60), Math.Min(60, history.Count))) t.AppendLine(r.ToCsv());
            t.AppendLine().AppendLine("EVENTS");
            foreach (string line in Store.LastEvents(150)) t.AppendLine(line);
            return Core.Redact(t.ToString(), Environment.UserName, Environment.MachineName);
        }
    }
}
