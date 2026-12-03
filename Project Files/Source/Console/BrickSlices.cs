/*  BrickSlices.cs

    Beta: two extra receivers ("slices" 3 and 4) for Brick2 boards whose FPGA has four DDCs (MAC 02:B2:05:xx, 4 receivers in discovery).
    Slice 3 = DDC2 (UDP port 1037) = ChannelMaster stream 2 = WDSP channel 4, slice 4 = DDC3 (port 1038) = stream 3 = WDSP channel 6.
    The DDC is tuned straight to the slice frequency (no shift in WDSP), audio goes through the normal aamix to the master AF.
    All four DDCs run on the sample rate of DDC0 (the FPGA takes it from DDC0), so a slice always uses the RX1 rate.
    No spectrum for the slices yet (S-meter only).
*/

using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace BrickSDR
{
    public partial class Console
    {
        internal sealed class BrickSlice
        {
            public readonly int Index;              // 0 = slice 3, 1 = slice 4
            public int Ddc { get { return 2 + Index; } }
            public int Stream { get { return 2 + Index; } }
            public int Chan { get { return 2 * Stream; } }
            public bool On;
            public double FreqMHz = 14.2;
            public int Mode;                        // index in BrickSliceModes
            public int Volume = 50;
            public int Pan = 0;                     // -100 left ... 100 right
            public bool Mute;
            public int AppliedRate;                 // rate the stream was last told
            public bool Silenced;                   // channel switched off because of TX
            public BrickSlice(int i) { Index = i; }
        }

        internal static readonly string[] BrickSliceModes = { "LSB", "USB", "CWL", "CWU", "AM", "SAM", "FM" };
        internal readonly BrickSlice[] brickSlices = { new BrickSlice(0), new BrickSlice(1) };
        private BrickSlicesForm brickSliceForm;
        private bool brickSlicesLoaded;
        private const double BrickSlicePitch = 600.0;

        // true when the connected board is a Brick2 with four DDCs (third MAC byte 05)
        public bool BrickSlicesAvailable { get { return BrickHardware.SliceCapable && NetworkIO.CurrentRadioProtocol == RadioProtocol.ETH; } }

        private string BrickSliceFile { get { return Path.Combine(AppDataPath, "slices.txt"); } }

        private void brickSlicesLoad()
        {
            if (brickSlicesLoaded) return;
            brickSlicesLoaded = true;
            try
            {
                if (!File.Exists(BrickSliceFile)) return;
                string[] lines = File.ReadAllLines(BrickSliceFile);
                for (int i = 0; i < 2 && i < lines.Length; i++)
                {
                    string[] p = lines[i].Split('|');
                    if (p.Length < 5) continue;
                    double f; int m, v, pan;
                    if (double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out f) && f > 0.0 && f < 60.0) brickSlices[i].FreqMHz = f;
                    if (int.TryParse(p[1], out m) && m >= 0 && m < BrickSliceModes.Length) brickSlices[i].Mode = m;
                    if (int.TryParse(p[2], out v) && v >= 0 && v <= 100) brickSlices[i].Volume = v;
                    if (int.TryParse(p[3], out pan) && pan >= -100 && pan <= 100) brickSlices[i].Pan = pan;
                    brickSlices[i].Mute = p[4] == "1";
                }
            }
            catch { }
        }

        private void brickSlicesSave()
        {
            try
            {
                string s = "";
                foreach (BrickSlice b in brickSlices)
                    s += b.FreqMHz.ToString("0.00000", CultureInfo.InvariantCulture) + "|" + b.Mode + "|" + b.Volume + "|" + b.Pan + "|" + (b.Mute ? "1" : "0") + "\n";
                File.WriteAllText(BrickSliceFile, s);
            }
            catch { }
        }

        public void brickShowSlices()
        {
            brickSlicesLoad();
            if (brickSliceForm == null || brickSliceForm.IsDisposed) brickSliceForm = new BrickSlicesForm(this);
            brickSliceForm.ShowAt();
        }

        // called from UpdateDDCs: adds the DDCs of the running slices (Protocol 2, four-DDC board)
        private void brickSliceDdcs(ref int ddcEnable, int[] rate)
        {
            if (!BrickSlicesAvailable) return;
            foreach (BrickSlice b in brickSlices)
            {
                if (!b.On) continue;
                ddcEnable |= 1 << b.Ddc;
                rate[b.Ddc] = rate[0] != 0 ? rate[0] : SampleRateRX1;       // one rate for all DDCs: the one of DDC0
            }
        }

        // tuning of the DDC: CW is offset by the pitch so that the carrier lands at the pitch tone
        private double brickSliceDdcMHz(BrickSlice b)
        {
            double off = 0.0;
            if (b.Mode == 2) off = +BrickSlicePitch;        // CWL: tone below the carrier
            else if (b.Mode == 3) off = -BrickSlicePitch;   // CWU
            return b.FreqMHz + off * 1e-6;
        }

        private void brickSliceFilter(BrickSlice b)
        {
            double lo, hi;
            DSPMode mode;
            switch (b.Mode)
            {
                case 0: mode = DSPMode.LSB; lo = -2900; hi = -100; break;
                case 1: mode = DSPMode.USB; lo = 100; hi = 2900; break;
                case 2: mode = DSPMode.CWL; lo = -BrickSlicePitch - 250; hi = -BrickSlicePitch + 250; break;
                case 3: mode = DSPMode.CWU; lo = BrickSlicePitch - 250; hi = BrickSlicePitch + 250; break;
                case 4: mode = DSPMode.AM; lo = -4500; hi = 4500; break;
                case 5: mode = DSPMode.SAM; lo = -4500; hi = 4500; break;
                default: mode = DSPMode.FM; lo = -8000; hi = 8000; break;
            }
            int ch = b.Chan;
            WDSP.SetRXAMode(ch, mode);
            WDSP.SetRXABandpassFreqs(ch, lo, hi);
            WDSP.RXANBPSetFreqs(ch, lo, hi);
            WDSP.SetRXASNBAOutputBandwidth(ch, lo, hi);
            if (mode == DSPMode.FM) WDSP.SetRXAFMDeviation(ch, 5000.0);
        }

        private void brickSliceGain(BrickSlice b)
        {
            WDSP.SetRXAPanelRun(b.Chan, true);
            WDSP.SetRXAPanelGain1(b.Chan, b.Mute ? 0.0 : 0.01 * b.Volume);
            WDSP.SetRXAPanelPan(b.Chan, 0.5 + b.Pan / 200.0);
        }

        private void brickSliceFreq(BrickSlice b)
        {
            if (!b.On || !BrickSlicesAvailable) return;
            NetworkIO.VFOfreq(b.Ddc, brickSliceDdcMHz(b), 0);
        }

        // full set up of a slice that was switched on / changed mode
        private unsafe void brickSliceApply(BrickSlice b)
        {
            if (!BrickSlicesAvailable) return;
            int rate = SampleRateRX1 > 0 ? SampleRateRX1 : 48000;
            if (b.On)
            {
                cmaster.SetXcmInrate(b.Stream, rate);
                b.AppliedRate = rate;
                cmaster.SetAAudioMixState((void*)0, 0, b.Chan, true);
                cmaster.SetAAudioMixWhat((void*)0, 0, b.Chan, true);
                brickSliceFilter(b);
                WDSP.SetRXAAGCMode(b.Chan, AGCMode.MED);
                WDSP.SetRXAAGCTop(b.Chan, 80.0);
                brickSliceGain(b);
                UpdateDDCs(rx2_enabled);                    // enables the DDC and sets its rate
                brickSliceFreq(b);
                b.Silenced = _mox;
                WDSP.SetChannelState(b.Chan, _mox ? 0 : 1, 0);
                WDSP.SetChannelState(b.Chan + 1, 0, 0);     // no sub-receiver
            }
            else
            {
                WDSP.SetChannelState(b.Chan, 0, 1);
                UpdateDDCs(rx2_enabled);
            }
        }

        // from brickTick: follows TX (slices are silent while transmitting) and a change of the RX1 rate
        private unsafe void brickSliceTick()
        {
            if (!brickSlicesLoaded) return;
            bool avail = BrickSlicesAvailable;
            foreach (BrickSlice b in brickSlices)
            {
                if (!b.On) continue;
                if (!avail) { b.On = false; continue; }     // radio changed
                if (_mox != b.Silenced)
                {
                    b.Silenced = _mox;
                    WDSP.SetChannelState(b.Chan, _mox ? 0 : 1, 0);
                }
                int rate = SampleRateRX1;
                if (rate > 0 && rate != b.AppliedRate)
                {
                    b.AppliedRate = rate;
                    cmaster.SetXcmInrate(b.Stream, rate);
                    UpdateDDCs(rx2_enabled);
                }
            }
        }

        internal sealed class BrickSlicesForm : Form
        {
            private readonly Console c;
            private readonly Row[] rows = new Row[2];
            private readonly Label note;
            private readonly Timer timer = new Timer { Interval = 250 };
            private bool syncing;

            private sealed class Row
            {
                public BrickBtn On, Mute, A, B;
                public BrickNum Freq, Vol, Pan;
                public BrickDropDown Mode, Step;
                public Label Meter;
            }

            private static readonly string[] StepNames = { "10 Hz", "100 Hz", "1 kHz", "5 kHz", "9 kHz", "10 kHz" };
            private static readonly decimal[] StepMHz = { 0.00001m, 0.0001m, 0.001m, 0.005m, 0.009m, 0.01m };

            public BrickSlicesForm(Console console)
            {
                c = console;
                Text = "Brick-SDR - Slices 3 and 4 (beta)";
                BackColor = cCard;
                ForeColor = cText;
                Font = new Font("Segoe UI", 9f);
                FormBorderStyle = FormBorderStyle.FixedSingle;
                MaximizeBox = false;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                ClientSize = new Size(640, 232);
                try { Icon = c.Icon; } catch { }

                note = new Label { Left = 12, Top = 8, Width = 616, Height = 34, ForeColor = cMuted };
                Controls.Add(note);
                for (int i = 0; i < 2; i++) rows[i] = build(i, 48 + i * 90);

                timer.Tick += (s, e) => refresh();
                VisibleChanged += (s, e) => { timer.Enabled = Visible; if (Visible) { sync(); refresh(); } };
                FormClosing += (s, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
            }

            private Row build(int i, int y)
            {
                BrickSlice b = c.brickSlices[i];
                Row r = new Row();
                Controls.Add(new Label { Text = "Slice " + (i + 3), Left = 12, Top = y + 6, AutoSize = true, Font = new Font("Segoe UI Semibold", 10f) });
                r.On = new BrickBtn { Text = "ON", Left = 12, Top = y + 28, Width = 56, Height = 28 };
                r.On.Click += (s, e) => { if (syncing) return; b.On = !b.On; c.brickSliceApply(b); sync(); };
                Controls.Add(r.On);

                Controls.Add(new Label { Text = "MHz", Left = 80, Top = y + 8, AutoSize = true, ForeColor = cMuted });
                r.Freq = new BrickNum { Left = 80, Top = y + 30, Width = 128, Height = 24, Minimum = 0.01m, Maximum = 55m, Increment = 0.001m, DecimalPlaces = 5, Value = (decimal)b.FreqMHz };
                r.Freq.ValueChanged += (s, e) => { if (syncing) return; b.FreqMHz = (double)r.Freq.Value; c.brickSliceFreq(b); c.brickSlicesSave(); };
                Controls.Add(r.Freq);

                Controls.Add(new Label { Text = "Step", Left = 216, Top = y + 8, AutoSize = true, ForeColor = cMuted });
                r.Step = new BrickDropDown { Left = 216, Top = y + 30, Width = 70, Height = 24 };
                r.Step.Items.AddRange(StepNames);
                r.Step.SelectedIndex = 2;
                r.Step.SelectedChanged += (s, e) => { if (r.Step.SelectedIndex >= 0) r.Freq.Increment = StepMHz[r.Step.SelectedIndex]; };
                r.Freq.Increment = StepMHz[2];
                Controls.Add(r.Step);

                r.A = new BrickBtn { Text = "= A", Left = 294, Top = y + 28, Width = 40, Height = 28 };
                r.A.Click += (s, e) => { r.Freq.Value = (decimal)(c.VFOAFreq); };
                r.B = new BrickBtn { Text = "= B", Left = 338, Top = y + 28, Width = 40, Height = 28 };
                r.B.Click += (s, e) => { r.Freq.Value = (decimal)(c.VFOBFreq); };
                Controls.Add(r.A); Controls.Add(r.B);

                Controls.Add(new Label { Text = "Mode", Left = 388, Top = y + 8, AutoSize = true, ForeColor = cMuted });
                r.Mode = new BrickDropDown { Left = 388, Top = y + 30, Width = 70, Height = 24 };
                r.Mode.Items.AddRange(BrickSliceModes);
                r.Mode.SelectedIndex = b.Mode;
                r.Mode.SelectedChanged += (s, e) =>
                {
                    if (syncing || r.Mode.SelectedIndex < 0) return;
                    b.Mode = r.Mode.SelectedIndex;
                    c.brickSliceFilter(b); c.brickSliceFreq(b); c.brickSlicesSave();
                };
                Controls.Add(r.Mode);

                Controls.Add(new Label { Text = "Volume", Left = 468, Top = y + 8, AutoSize = true, ForeColor = cMuted });
                r.Vol = new BrickNum { Left = 468, Top = y + 30, Width = 80, Height = 24, Minimum = 0, Maximum = 100, Increment = 5, Value = b.Volume };
                r.Vol.ValueChanged += (s, e) => { if (syncing) return; b.Volume = (int)r.Vol.Value; c.brickSliceGain(b); c.brickSlicesSave(); };
                Controls.Add(r.Vol);

                r.Mute = new BrickBtn { Text = "Mute", Left = 556, Top = y + 28, Width = 72, Height = 28 };
                r.Mute.Click += (s, e) => { if (syncing) return; b.Mute = !b.Mute; c.brickSliceGain(b); c.brickSlicesSave(); sync(); };
                Controls.Add(r.Mute);

                Controls.Add(new Label { Text = "Pan", Left = 80, Top = y + 62, AutoSize = true, ForeColor = cMuted });
                r.Pan = new BrickNum { Left = 112, Top = y + 58, Width = 96, Height = 24, Minimum = -100, Maximum = 100, Increment = 10, Value = b.Pan };
                r.Pan.ValueChanged += (s, e) => { if (syncing) return; b.Pan = (int)r.Pan.Value; c.brickSliceGain(b); c.brickSlicesSave(); };
                Controls.Add(r.Pan);

                r.Meter = new Label { Left = 220, Top = y + 62, Width = 408, Height = 20, ForeColor = cMuted };
                Controls.Add(r.Meter);
                return r;
            }

            private void sync()
            {
                syncing = true;
                try
                {
                    bool avail = c.BrickSlicesAvailable;
                    for (int i = 0; i < 2; i++)
                    {
                        BrickSlice b = c.brickSlices[i];
                        rows[i].On.On = b.On;
                        rows[i].Mute.On = b.Mute;
                        rows[i].On.Enabled = avail;
                    }
                }
                finally { syncing = false; }
            }

            private void refresh()
            {
                bool avail = c.BrickSlicesAvailable;
                note.Text = avail
                    ? "Extra receivers on DDC2 and DDC3 of this Brick2. All four receivers share the sample rate of RX1. Silent while transmitting."
                    : "This needs a connected Brick2 with four receivers (MAC 02:B2:05...). Connect the board first.";
                for (int i = 0; i < 2; i++)
                {
                    BrickSlice b = c.brickSlices[i];
                    rows[i].On.On = b.On;
                    rows[i].On.Enabled = avail;
                    if (b.On)
                    {
                        double dbm = WDSP.GetRXAMeter(b.Chan, WDSP.rxaMeterType.RXA_S_AV);
                        rows[i].Meter.Text = "Signal " + dbm.ToString("0", CultureInfo.InvariantCulture) + " dB" + (b.Silenced ? "   (TX)" : "");
                    }
                    else rows[i].Meter.Text = "off";
                }
            }

            public void ShowAt()
            {
                if (!Visible)
                {
                    Rectangle r = c.Bounds;
                    Location = new Point(Math.Max(0, r.Left + 80), Math.Max(0, r.Top + 120));
                    Show(c);
                }
                else BringToFront();
            }
        }
    }
}
