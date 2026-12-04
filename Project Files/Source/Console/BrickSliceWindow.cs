/*  BrickSliceWindow.cs

    One window per extra receiver (slice 3 / slice 4): a resizable, movable window with its own controls, spectrum and waterfall.
    The picture comes from the WDSP analyzer with the id of the slice's ChannelMaster stream (2 / 3), which ChannelMaster feeds
    when SetRunPanadapter(stream, true) is on. The analyzer is set up here with the pixel width of the view, the display is
    independent of the main Display class (no shared statics).
*/

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BrickSDR
{
    public partial class Console
    {
        // spectrum + waterfall of one slice
        internal sealed unsafe class BrickSliceView : Control
        {
            private const int LeftMargin = 44, ScaleH = 18;
            private readonly BrickSlice b;
            private readonly Console c;
            private float[] pix = new float[0];
            private Bitmap wf;
            private int wfW, wfH;
            private static readonly int[] palette = makePalette();
            private double lowHz, highHz;                   // frequencies of first / last pixel, relative to the DDC centre
            public double Split = 0.38;                     // part of the height used by the spectrum
            private bool dragSplit;
            private float lo = -130f, hi = -50f;            // dB range used for drawing (follows the data while Auto)
            private int mouseX = -1, mouseY = -1;
            private int armedPixels, armedRate, armedFft;
            private double armedZoom;
            private bool armedOn;
            public string CursorText = "";

            public BrickSliceView(Console console, BrickSlice slice)
            {
                c = console; b = slice;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = Color.Black;
                Cursor = Cursors.Cross;
                TabStop = true;
                MouseEnter += (s, e) => { Form f = FindForm(); if (f != null && Form.ActiveForm == f) Focus(); };     // the wheel goes to the view under the mouse
                // wheel = tune by the step of the window, Ctrl + wheel = zoom
                MouseWheel += (s, e) =>
                {
                    if ((ModifierKeys & Keys.Control) != 0) { zoom(e.Delta > 0 ? 1.4 : 1 / 1.4); return; }
                    int notches = Math.Max(1, Math.Abs(e.Delta) / 120);
                    c.brickSliceSetFreq(b, b.FreqMHz + Math.Sign(e.Delta) * notches * b.StepMHz);
                };
            }

            private int plotW { get { return Math.Max(16, Width - LeftMargin); } }
            private int specH { get { return Math.Max(40, (int)(Height * Split)); } }

            private static int[] makePalette()
            {
                double[][] st = {
                    new double[] { 0.00,   0,   0,  20 }, new double[] { 0.18,   0,   0, 150 }, new double[] { 0.36,   0, 140, 220 },
                    new double[] { 0.54,   0, 200,  60 }, new double[] { 0.72, 240, 230,   0 }, new double[] { 0.88, 255, 110,   0 },
                    new double[] { 1.00, 255, 255, 255 } };
                int[] p = new int[256];
                for (int i = 0; i < 256; i++)
                {
                    double t = i / 255.0; int k = 0;
                    while (k < st.Length - 2 && t > st[k + 1][0]) k++;
                    double u = (t - st[k][0]) / (st[k + 1][0] - st[k][0]); u = Math.Max(0, Math.Min(1, u));
                    int r = (int)(st[k][1] + (st[k + 1][1] - st[k][1]) * u), g = (int)(st[k][2] + (st[k + 1][2] - st[k][2]) * u), bl = (int)(st[k][3] + (st[k + 1][3] - st[k][3]) * u);
                    p[i] = (255 << 24) | (r << 16) | (g << 8) | bl;
                }
                return p;
            }

            private void zoom(double f)
            {
                b.Zoom = Math.Max(1.0, Math.Min(32.0, b.Zoom * f));
            }

            // sets up (or stops) the analyzer; called from the timer when anything it depends on changed
            public void Arm()
            {
                bool want = b.On && Visible && Width > 60;
                int rate = c.SampleRateRX1 > 0 ? c.SampleRateRX1 : 48000;
                int n = plotW;
                if (!want)
                {
                    if (armedOn) { cmaster.SetRunPanadapter(b.Stream, false); armedOn = false; }
                    return;
                }
                if (armedOn && n == armedPixels && rate == armedRate && Math.Abs(b.Zoom - armedZoom) < 1e-9) return;

                int fft = rate >= 192000 ? 8192 : 4096;
                const int frame = 20;
                int overlap = (int)Math.Max(0.0, Math.Ceiling(fft - (double)rate / frame));
                int clip = (int)Math.Floor(0.04 * fft);
                double bin = (double)rate / fft;
                int binsPer = fft - 1 - 2 * clip;
                double intervals = binsPer - 1;
                double width = intervals / b.Zoom;
                double clipL = (intervals - width) / 2.0, clipH = intervals - width - clipL;
                lowHz = -(intervals / 2.0 - clipL) * bin;
                highHz = (intervals / 2.0 - clipH) * bin;
                int maxW = fft + (int)Math.Min(0.1 * rate, 0.1 * fft * frame);

                int[] flip = { 0 };
                GCHandle h = GCHandle.Alloc(flip, GCHandleType.Pinned);
                try
                {
                    SpecHPSDRDLL.SetAnalyzer(b.Stream, 1, 1, 1, h.AddrOfPinnedObject(), fft, cmaster.GetBuffSize(rate), 4, 14.0, overlap, clip,
                        clipL, clipH, n, 1, 0, 0.0, 0.0, maxW);
                }
                finally { h.Free(); }
                SpecHPSDRDLL.SetDisplayDetectorMode(b.Stream, 0, 2);        // average of the bins that fall into one pixel
                SpecHPSDRDLL.SetDisplayAverageMode(b.Stream, 0, 3);
                SpecHPSDRDLL.SetDisplayNumAverage(b.Stream, 0, 6);
                SpecHPSDRDLL.SetDisplayAvBackmult(b.Stream, 0, 0.8);
                cmaster.SetRunPanadapter(b.Stream, true);
                armedOn = true; armedPixels = n; armedRate = rate; armedZoom = b.Zoom; armedFft = fft;
                if (pix.Length != n) pix = new float[n];
                if (wf != null) { wf.Dispose(); wf = null; }       // old lines have another frequency scale
                newWaterfall();
            }

            public void Disarm()
            {
                if (armedOn) { cmaster.SetRunPanadapter(b.Stream, false); armedOn = false; }
            }

            private void newWaterfall()
            {
                int h = Math.Max(8, Height - specH - ScaleH * 2 - 4);
                if (wf != null && wfW == plotW && wfH == h) return;
                if (wf != null) wf.Dispose();
                wfW = plotW; wfH = h;
                wf = new Bitmap(wfW, wfH, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(wf)) g.Clear(Color.FromArgb(0, 0, 20));
            }

            // new data: returns true when a frame was taken
            public bool Pull()
            {
                if (!armedOn || pix.Length != armedPixels || armedPixels <= 0) return false;
                int flag = 0;
                fixed (float* p = pix) SpecHPSDRDLL.GetPixels(b.Stream, 0, p, ref flag);
                if (flag == 0) return false;
                // range
                int n = pix.Length;
                float mx = float.MinValue, sum = 0; int cnt = 0;
                float[] tmp = new float[n];
                Array.Copy(pix, tmp, n); Array.Sort(tmp);
                int q = Math.Max(1, (int)(n * 0.4));
                for (int i = 0; i < q; i++) { sum += tmp[i]; cnt++; }
                float floor = sum / cnt; mx = tmp[n - 1];
                if (b.Auto)
                {
                    float nlo = floor - 6f, nhi = Math.Max(mx + 3f, floor + 35f);
                    lo = lo * 0.92f + nlo * 0.08f; hi = hi * 0.92f + nhi * 0.08f;
                    b.DbLo = (int)lo; b.DbHi = (int)hi;
                }
                else { lo = b.DbLo; hi = b.DbHi; }
                // waterfall line
                newWaterfall();
                BitmapData d = wf.LockBits(new Rectangle(0, 0, wfW, wfH), ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
                try
                {
                    byte* p0 = (byte*)d.Scan0; long stride = d.Stride;
                    if (wfH > 1) Buffer.MemoryCopy(p0, p0 + stride, stride * (wfH - 1), stride * (wfH - 1));
                    int* row = (int*)p0;
                    float span = Math.Max(10f, hi - lo);
                    for (int x = 0; x < wfW; x++)
                    {
                        float v = x < n ? pix[x] : lo;
                        int k = (int)((v - lo) / span * 255f);
                        row[x] = palette[k < 0 ? 0 : (k > 255 ? 255 : k)];
                    }
                }
                finally { wf.UnlockBits(d); }
                Invalidate();
                return true;
            }

            // Hz relative to the DDC centre at plot x
            private double hzAt(int x)
            {
                int n = plotW;
                return lowHz + (x - LeftMargin) * (highHz - lowHz) / Math.Max(1, n - 1);
            }
            private int xAt(double hz)
            {
                int n = plotW;
                return LeftMargin + (int)Math.Round((hz - lowHz) / (highHz - lowHz) * (n - 1));
            }

            private double ddcHz { get { return c.brickSliceDdcMHz(b) * 1e6; } }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(Color.Black);
                int sh = specH;
                int n = plotW;
                using (Font f = new Font("Segoe UI", 8f))
                using (Pen grid = new Pen(Color.FromArgb(48, 56, 72)))
                using (Brush txt = new SolidBrush(Color.FromArgb(150, 160, 180)))
                {
                    if (!armedOn || highHz <= lowHz)
                    {
                        g.DrawString(b.On ? "waiting for data..." : "slice is off: press ON", f, txt, LeftMargin + 12, 12);
                        return;
                    }
                    float span = Math.Max(10f, hi - lo);
                    // dB grid
                    int step = span > 70 ? 20 : 10;
                    for (int db = (int)(Math.Ceiling(lo / step) * step); db <= hi; db += step)
                    {
                        float y = sh - (db - lo) / span * (sh - 2);
                        g.DrawLine(grid, LeftMargin, y, Width, y);
                        g.DrawString(db.ToString(CultureInfo.InvariantCulture), f, txt, 2, y - 7);
                    }
                    // passband and marker
                    double mk = (b.FreqMHz * 1e6) - ddcHz;
                    int xl = xAt(b.FLo), xh = xAt(b.FHi);
                    using (Brush pb = new SolidBrush(Color.FromArgb(40, 255, 140, 0)))
                    {
                        g.FillRectangle(pb, Math.Min(xl, xh), 0, Math.Abs(xh - xl) + 1, sh);
                        g.FillRectangle(pb, Math.Min(xl, xh), sh + ScaleH, Math.Abs(xh - xl) + 1, Height - sh - ScaleH);
                    }
                    // spectrum line
                    if (pix.Length == n && n > 1)
                    {
                        PointF[] pts = new PointF[n];
                        for (int i = 0; i < n; i++)
                        {
                            float y = sh - (pix[i] - lo) / span * (sh - 2);
                            pts[i] = new PointF(LeftMargin + i, Math.Max(0, Math.Min(sh, y)));
                        }
                        using (GraphicsPath fill = new GraphicsPath())
                        {
                            List<PointF> poly = new List<PointF>(pts);
                            poly.Add(new PointF(LeftMargin + n - 1, sh)); poly.Add(new PointF(LeftMargin, sh));
                            fill.AddPolygon(poly.ToArray());
                            using (Brush fb = new SolidBrush(Color.FromArgb(70, 0, 120, 200))) g.FillPath(fb, fill);
                        }
                        using (Pen lp = new Pen(Color.FromArgb(120, 210, 255), 1f)) g.DrawLines(lp, pts);
                    }
                    // frequency scale
                    double bw = highHz - lowHz;
                    double[] steps = { 100, 200, 500, 1000, 2000, 5000, 10000, 20000, 50000, 100000, 200000 };
                    double st = steps[steps.Length - 1];
                    foreach (double s in steps) if (s / bw * n >= 90) { st = s; break; }
                    double abs0 = ddcHz;
                    double first = Math.Ceiling((abs0 + lowHz) / st) * st;
                    using (Brush sb = new SolidBrush(Color.FromArgb(24, 28, 38))) g.FillRectangle(sb, 0, sh, Width, ScaleH);
                    for (double fa = first; fa <= abs0 + highHz; fa += st)
                    {
                        int x = xAt(fa - abs0);
                        g.DrawLine(grid, x, 0, x, sh);
                        string t = st >= 1000 ? (fa / 1e6).ToString("0.000", CultureInfo.InvariantCulture) : (fa / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
                        g.DrawString(t, f, txt, x - 22, sh + 2);
                    }
                    // waterfall
                    if (wf != null) g.DrawImageUnscaled(wf, LeftMargin, sh + ScaleH);
                    // marker line
                    int xm = xAt(mk);
                    using (Pen mp = new Pen(Color.FromArgb(220, 255, 70, 50), 1f)) g.DrawLine(mp, xm, 0, xm, Height);
                    // divider
                    using (Pen dp = new Pen(Color.FromArgb(90, 100, 120))) g.DrawLine(dp, 0, sh + ScaleH - 1, Width, sh + ScaleH - 1);
                    // cursor read-out
                    if (mouseX >= LeftMargin && mouseX < LeftMargin + n)
                    {
                        double fa = abs0 + hzAt(mouseX);
                        CursorText = (fa / 1e6).ToString("0.00000", CultureInfo.InvariantCulture) + " MHz";
                        using (Brush wb = new SolidBrush(Color.White)) g.DrawString(CursorText, f, wb, Math.Min(Width - 90, mouseX + 10), 2);
                    }
                }
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                mouseX = e.X; mouseY = e.Y;
                if (dragSplit) { Split = Math.Max(0.12, Math.Min(0.85, (double)e.Y / Math.Max(1, Height))); newWaterfall(); Invalidate(); return; }
                Cursor = Math.Abs(e.Y - (specH + ScaleH / 2)) <= 3 ? Cursors.HSplit : Cursors.Cross;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); mouseX = -1; Invalidate(); }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                if (Math.Abs(e.Y - (specH + ScaleH / 2)) <= 3) { dragSplit = true; Capture = true; return; }
                if (!armedOn || e.X < LeftMargin) return;
                // retune so that the clicked frequency lands on the marker
                double hz = hzAt(e.X);
                double markerHz = b.FreqMHz * 1e6 - ddcHz;
                double nf = b.FreqMHz * 1e6 + (hz - markerHz);
                nf = Math.Round(nf / 10.0) * 10.0;
                c.brickSliceSetFreq(b, nf / 1e6);
            }

            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (dragSplit) { dragSplit = false; Capture = false; } }

            protected override void Dispose(bool disposing)
            {
                if (disposing && wf != null) { wf.Dispose(); wf = null; }
                base.Dispose(disposing);
            }
        }

        // the window
        internal sealed class BrickSliceWindow : Form
        {
            private readonly Console c;
            private readonly BrickSlice b;
            private readonly BrickSliceView view;
            private BrickBtn on, mute, bA, bB, auto;
            private BrickNum freq, vol, pan, dbLo, dbHi;
            private BrickDropDown mode, step, band, span;
            private int spanRate;
            private Label meter, note;
            private readonly Timer timer = new Timer { Interval = 40 };
            private bool syncing;
            private int tick;
            private static readonly string[] StepNames = { "10 Hz", "100 Hz", "1 kHz", "5 kHz", "9 kHz", "10 kHz", "100 kHz", "1 MHz" };
            private static readonly decimal[] StepMHz = { 0.00001m, 0.0001m, 0.001m, 0.005m, 0.009m, 0.01m, 0.1m, 1m };

            public BrickSliceWindow(Console console, BrickSlice slice)
            {
                c = console; b = slice;
                Text = "Brick-SDR - Slice " + (b.Index + 3);
                BackColor = cCard;
                ForeColor = cText;
                Font = new Font("Segoe UI", 9f);
                FormBorderStyle = FormBorderStyle.Sizable;
                MinimumSize = new Size(700, 340);
                ShowInTaskbar = true;
                StartPosition = FormStartPosition.Manual;
                ClientSize = new Size(760, 480);
                try { Icon = c.Icon; } catch { }

                Panel top = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = cCard };
                Controls.Add(top);
                view = new BrickSliceView(c, b) { Dock = DockStyle.Fill };
                Controls.Add(view);
                view.BringToFront();

                on = new BrickBtn { Text = "ON", Left = 8, Top = 8, Width = 52, Height = 28 };
                on.Click += (s, e) => { if (syncing) return; c.brickSliceToggle(b); };
                top.Controls.Add(on);
                band = new BrickDropDown { Left = 66, Top = 10, Width = 70, Height = 24 };
                band.Items.AddRange(BrickSliceBandNames);
                band.SelectedChanged += (s, e) => { if (!syncing && band.SelectedIndex >= 0) c.brickSliceSetBand(b, band.SelectedIndex); };
                top.Controls.Add(band);
                freq = new BrickNum { Left = 142, Top = 10, Width = 130, Height = 24, Minimum = 0.01m, Maximum = 55m, Increment = 0.001m, DecimalPlaces = 5, Value = (decimal)b.FreqMHz };
                freq.ValueChanged += (s, e) => { if (!syncing) c.brickSliceSetFreq(b, (double)freq.Value, false); };
                freq.DigitWheel = true;                       // the wheel on a digit of the frequency changes that digit
                top.Controls.Add(freq);
                step = new BrickDropDown { Left = 278, Top = 10, Width = 66, Height = 24 };
                step.Items.AddRange(StepNames); step.SelectedIndex = 2; freq.Increment = StepMHz[2];
                step.SelectedChanged += (s, e) => { if (step.SelectedIndex >= 0) { freq.Increment = StepMHz[step.SelectedIndex]; b.StepMHz = (double)StepMHz[step.SelectedIndex]; } };
                top.Controls.Add(step);
                bA = new BrickBtn { Text = "= A", Left = 350, Top = 8, Width = 40, Height = 28 };
                bA.Click += (s, e) => c.brickSliceSetFreq(b, c.VFOAFreq);
                bB = new BrickBtn { Text = "= B", Left = 394, Top = 8, Width = 40, Height = 28 };
                bB.Click += (s, e) => c.brickSliceSetFreq(b, c.VFOBFreq);
                top.Controls.Add(bA); top.Controls.Add(bB);
                mode = new BrickDropDown { Left = 440, Top = 10, Width = 62, Height = 24 };
                mode.Items.AddRange(BrickSliceModes); mode.SelectedIndex = b.Mode;
                mode.SelectedChanged += (s, e) => { if (syncing || mode.SelectedIndex < 0) return; b.Mode = mode.SelectedIndex; c.brickSliceFilter(b); c.brickSliceFreq(b); c.brickSlicesSave(); };
                top.Controls.Add(mode);
                top.Controls.Add(new Label { Text = "Vol", Left = 510, Top = 14, AutoSize = true, ForeColor = cMuted });
                vol = new BrickNum { Left = 530, Top = 10, Width = 82, Height = 24, Minimum = 0, Maximum = 100, Increment = 5, Value = b.Volume };
                vol.ValueChanged += (s, e) => { if (syncing) return; b.Volume = (int)vol.Value; c.brickSliceGain(b); c.brickSlicesSave(); };
                top.Controls.Add(vol);
                mute = new BrickBtn { Text = "Mute", Left = 618, Top = 8, Width = 58, Height = 28 };
                mute.Click += (s, e) => { if (syncing) return; b.Mute = !b.Mute; c.brickSliceGain(b); c.brickSlicesSave(); };
                top.Controls.Add(mute);

                top.Controls.Add(new Label { Text = "Pan", Left = 8, Top = 46, AutoSize = true, ForeColor = cMuted });
                pan = new BrickNum { Left = 36, Top = 42, Width = 92, Height = 24, Minimum = -100, Maximum = 100, Increment = 10, Value = b.Pan };
                pan.ValueChanged += (s, e) => { if (syncing) return; b.Pan = (int)pan.Value; c.brickSliceGain(b); c.brickSlicesSave(); };
                top.Controls.Add(pan);
                auto = new BrickBtn { Text = "Auto", Left = 136, Top = 40, Width = 52, Height = 28 };
                auto.Click += (s, e) => { b.Auto = !b.Auto; c.brickSlicesSave(); };
                top.Controls.Add(auto);
                top.Controls.Add(new Label { Text = "Low", Left = 196, Top = 46, AutoSize = true, ForeColor = cMuted });
                dbLo = new BrickNum { Left = 222, Top = 42, Width = 84, Height = 24, Minimum = -200, Maximum = 0, Increment = 5, Value = b.DbLo };
                dbLo.ValueChanged += (s, e) => { if (syncing) return; b.Auto = false; b.DbLo = (int)dbLo.Value; };
                top.Controls.Add(dbLo);
                top.Controls.Add(new Label { Text = "High", Left = 312, Top = 46, AutoSize = true, ForeColor = cMuted });
                dbHi = new BrickNum { Left = 340, Top = 42, Width = 84, Height = 24, Minimum = -200, Maximum = 20, Increment = 5, Value = b.DbHi };
                dbHi.ValueChanged += (s, e) => { if (syncing) return; b.Auto = false; b.DbHi = (int)dbHi.Value; };
                top.Controls.Add(dbHi);
                // width of the picture: a part of the sample rate (zoom 1, 2, 4 ... 32); the rate itself is the one of RX1 for all receivers
                span = new BrickDropDown { Left = 440, Top = 42, Width = 92, Height = 24 };
                span.SelectedChanged += (s, e) => { if (syncing || span.SelectedIndex < 0) return; b.Zoom = Math.Pow(2, span.SelectedIndex); c.brickSlicesSave(); };
                top.Controls.Add(span);
                meter = new Label { Left = 540, Top = 46, Width = 216, Height = 20, ForeColor = cMuted };
                top.Controls.Add(meter);
                note = new Label { Visible = false };

                timer.Tick += (s, e) => onTick();
                VisibleChanged += (s, e) => { timer.Enabled = Visible; if (!Visible) view.Disarm(); else sync(true); };
                FormClosing += (s, e) =>
                {
                    if (e.CloseReason == CloseReason.UserClosing)
                    {
                        e.Cancel = true; saveBounds(); Hide(); b.WinOpen = false;
                        if (b.On) { b.On = false; c.brickSliceApply(b); }        // closing the window (cross) switches the slice off
                        c.brickSlicesSave();
                    }
                    else view.Disarm();
                };
                ResizeEnd += (s, e) => { saveBounds(); c.brickSlicesSave(); };
                LocationChanged += (s, e) => saveBounds();
            }

            private void saveBounds() { if (WindowState == FormWindowState.Normal && Visible) b.Win = Bounds; }

            public void ShowAt(Rectangle fallback)
            {
                if (b.Win.Width >= 300 && b.Win.Height >= 240 && Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(b.Win))) Bounds = b.Win;
                else Bounds = fallback;
                b.WinOpen = true;
                if (!Visible) Show(c); else BringToFront();
            }

            private void sync(bool all)
            {
                syncing = true;
                try
                {
                    on.On = b.On; mute.On = b.Mute; auto.On = b.Auto;
                    on.Enabled = c.BrickSlicesAvailable;
                    decimal f = (decimal)Math.Round(b.FreqMHz, 5);
                    if (freq.Value != f) freq.Value = f;
                    if (mode.SelectedIndex != b.Mode) mode.SelectedIndex = b.Mode;
                    int rate = c.SampleRateRX1 > 0 ? c.SampleRateRX1 : 48000;
                    if (rate != spanRate)
                    {
                        spanRate = rate;
                        List<string> items = new List<string>();
                        for (int z = 1; z <= 32; z *= 2) items.Add((rate * 0.92 / z / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " kHz");
                        span.SetItems(items);
                    }
                    int zi = (int)Math.Round(Math.Log(Math.Max(1.0, b.Zoom), 2));
                    if (zi >= 0 && zi < span.Items.Count && span.SelectedIndex != zi) span.SelectedIndex = zi;
                    int bd = brickSliceBandOf(b.FreqMHz);
                    if (bd >= 0 && band.SelectedIndex != bd) band.SelectedIndex = bd;
                    if (vol.Value != b.Volume) vol.Value = b.Volume;
                    if (pan.Value != b.Pan) pan.Value = b.Pan;
                    if (dbLo.Value != b.DbLo) dbLo.Value = b.DbLo;
                    if (dbHi.Value != b.DbHi) dbHi.Value = b.DbHi;
                }
                finally { syncing = false; }
            }

            private void onTick()
            {
                tick++;
                try
                {
                    view.Arm();
                    view.Pull();
                    if (tick % 6 == 0)
                    {
                        sync(false);
                        bool avail = c.BrickSlicesAvailable;
                        if (!avail) meter.Text = "needs a 4-receiver radio";
                        else if (b.Blocked) meter.Text = "busy: diversity / PureSignal";
                        else if (b.On)
                        {
                            double dbm = WDSP.GetRXAMeter(b.Chan, WDSP.rxaMeterType.RXA_S_AV);
                            meter.Text = "Signal " + dbm.ToString("0", CultureInfo.InvariantCulture) + " dB" + (b.Silenced ? "   (TX)" : "");
                        }
                        else meter.Text = "off";
                    }
                }
                catch { }
            }
        }
    }
}
