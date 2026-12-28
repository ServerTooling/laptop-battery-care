using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace BatteryCare
{
    // One line over time. Breaks in the line are times when the app wasn't running.
    public class Graph : Control
    {
        private readonly string title;
        private readonly string unit;
        private readonly Func<Reading, double> value;
        private readonly double fixedTop;
        private List<Reading> readings = new List<Reading>();
        private double hours = 24;

        public Graph(string title, string unit, double fixedTop, Func<Reading, double> value)
        {
            this.title = title; this.unit = unit; this.fixedTop = fixedTop; this.value = value;
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = SystemColors.Window;
            Dock = DockStyle.Fill;
            AccessibleName = title;
        }

        public void Show(List<Reading> data, double span)
        {
            readings = data; hours = span;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int h = Font.Height;
            Rectangle area = new Rectangle(h * 4, h * 2, Width - h * 5, Height - h * 4);
            if (area.Width < 10 || area.Height < 10) return;
            DateTime end = DateTime.UtcNow, start = end.AddHours(-hours);
            double slot = hours * 60 / 144;   // average over slots, or a week of readings is a solid block

            List<List<PointF>> lines = new List<List<PointF>>();
            double top = fixedTop;
            foreach (List<Reading> part in Core.Segments(readings, Math.Max(5, slot * 1.5)))
            {
                List<PointF> line = new List<PointF>();
                for (int i = 0; i < part.Count; )
                {
                    double sum = 0, when = 0; int n = 0;
                    DateTime from = part[i].Time;
                    for (; i < part.Count && (part[i].Time - from).TotalMinutes < slot; i++, n++)
                    {
                        sum += value(part[i]);
                        when += (part[i].Time - start).TotalHours;
                    }
                    line.Add(new PointF((float)(when / n), (float)(sum / n)));
                    top = Math.Max(top, sum / n);
                }
                lines.Add(line);
            }
            top = Math.Ceiling(top / 10) * 10;

            using (Pen grid = new Pen(Color.FromArgb(50, SystemColors.WindowText)))
            using (Brush text = new SolidBrush(SystemColors.WindowText))
            using (Pen pen = new Pen(Color.FromArgb(0x25, 0x7d, 0xe0), Math.Max(2f, h / 8f)))
            using (Brush dot = new SolidBrush(pen.Color))
            using (StringFormat right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            using (StringFormat middle = new StringFormat { Alignment = StringAlignment.Center })
            {
                g.DrawString(title, Font, text, 0, 0);
                for (int i = 0; i <= 4; i++)
                {
                    float y = area.Bottom - area.Height * i / 4f;
                    g.DrawLine(grid, area.Left, y, area.Right, y);
                    g.DrawString((top * i / 4).ToString("0.#", CultureInfo.CurrentCulture) + unit, Font, text, area.Left - h / 3f, y, right);
                    DateTime t = start.AddHours(hours * i / 4).ToLocalTime();
                    g.DrawString(t.ToString(hours > 48 ? "ddd d" : "t", CultureInfo.CurrentCulture), Font, text,
                        area.Left + area.Width * i / 4f, area.Bottom + h / 3f, middle);
                }
                if (lines.Count == 0)
                    g.DrawString("No readings yet. The app records one a minute while it runs.", Font, text,
                        area.Left + area.Width / 2f, area.Top + area.Height / 2f, middle);
                foreach (List<PointF> line in lines)
                {
                    PointF[] p = line.ConvertAll(q => new PointF(
                        (float)(area.Left + area.Width * q.X / hours), (float)(area.Bottom - area.Height * q.Y / top))).ToArray();
                    if (p.Length > 1) g.DrawLines(pen, p);
                    else g.FillEllipse(dot, p[0].X - pen.Width, p[0].Y - pen.Width, pen.Width * 2, pen.Width * 2);
                }
            }
        }
    }
}
