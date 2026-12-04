/*  BrickSlices.cs

    Beta: two extra receivers ("slices" 3 and 4) for Brick2 boards whose FPGA has four DDCs (MAC 02:B2:05:xx, 4 receivers in discovery).
    Slice 3 = DDC2 (UDP port 1037) = ChannelMaster stream 2 = WDSP channel 4, slice 4 = DDC3 (port 1038) = stream 3 = WDSP channel 6.
    The DDC is tuned straight to the slice frequency (no shift in WDSP), audio goes through the normal aamix to the master AF.
    All four DDCs run on the sample rate of DDC0 (the FPGA takes it from DDC0), so a slice always uses the RX1 rate.
    Each slice has its own window with spectrum and waterfall (BrickSliceWindow.cs).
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
            public int Ddc { get { return BrickSliceKind == BrickSliceKinds.Angelia ? Index : 2 + Index; } }   // Brick2 4rx: DDC2/3, ANAN-100D class: the free DDC0/1
            public bool Blocked;                    // DDC busy with diversity or PureSignal
            public bool FtWide;                     // FT8 / FT4 decoding: USB with 100..3100 Hz
            public bool PreSaved;                   // frequency and mode from before the FT8 / FT4 window took the slice (given back when it lets go)
            public double PreFreq; public int PreMode;
            public bool NeedFreq;                   // the DDC frequency has to be sent again (it was used by something else)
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
            public double Zoom = 1.0;               // spectrum zoom
            public bool Auto = true;                // automatic dB range
            public int DbLo = -130, DbHi = -50;
            public double FLo = 100, FHi = 2900;    // passband relative to the DDC centre (for the picture)
            public Rectangle Win;                   // window position and size
            public bool WinOpen;
            public double StepMHz = 0.001;          // step of the mouse wheel and of the frequency field
            public readonly double[] BandMem = new double[12];   // last frequency per band (0 = none)
            public BrickSlice(int i) { Index = i; }
        }

        internal static readonly string[] BrickSliceModes = { "LSB", "USB", "CWL", "CWU", "AM", "SAM", "FM" };
        internal readonly BrickSlice[] brickSlices = { new BrickSlice(0), new BrickSlice(1) };
        private readonly BrickSliceWindow[] brickSliceWins = new BrickSliceWindow[2];
        private bool brickSlicesLoaded;
        private const double BrickSlicePitch = 600.0;

        // true when the connected board is a Brick2 with four DDCs (third MAC byte 05)
        internal enum BrickSliceKinds { None, Hermes4, Angelia }

        // None: two-receiver radio. Hermes4: Brick2 with four DDCs, the extra slices are DDC2 / DDC3 (ports 1037 / 1038).
        // Angelia: ANAN-100D class (Brick3 included) where RX1 / RX2 run on DDC2 / DDC3 and DDC0 / DDC1 are free for the extra slices
        internal static BrickSliceKinds BrickSliceKind
        {
            get
            {
                if (NetworkIO.CurrentRadioProtocol != RadioProtocol.ETH) return BrickSliceKinds.None;
                if (BrickHardware.SliceCapable) return BrickSliceKinds.Hermes4;
                switch (HardwareSpecific.Model)
                {
                    case HPSDRModel.ANAN100D: case HPSDRModel.ANAN200D: case HPSDRModel.ORIONMKII: case HPSDRModel.ANAN7000D:
                    case HPSDRModel.ANAN8000D: case HPSDRModel.ANAN_G2: case HPSDRModel.ANAN_G2_1K: case HPSDRModel.ANVELINAPRO3:
                        return BrickSliceKinds.Angelia;
                }
                return BrickSliceKinds.None;
            }
        }

        public bool BrickSlicesAvailable { get { return BrickSliceKind != BrickSliceKinds.None; } }

        // true while a running slice uses this DDC (the stock code must not write the RX1 frequency into it)
        internal bool brickSliceOwnsDdc(int ddc)
        {
            foreach (BrickSlice b in brickSlices) if (b.On && !b.Blocked && b.Ddc == ddc) return true;
            return false;
        }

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
                    BrickSlice s = brickSlices[i];
                    string[] p = lines[i].Split('|');
                    if (p.Length < 5) continue;
                    double f, z; int m, v, pan, a, l, h, x, y, w, ht;
                    if (double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out f) && f > 0.0 && f < 60.0) s.FreqMHz = f;
                    if (int.TryParse(p[1], out m) && m >= 0 && m < BrickSliceModes.Length) s.Mode = m;
                    if (int.TryParse(p[2], out v) && v >= 0 && v <= 100) s.Volume = v;
                    if (int.TryParse(p[3], out pan) && pan >= -100 && pan <= 100) s.Pan = pan;
                    s.Mute = p[4] == "1";
                    if (p.Length >= 9)
                    {
                        if (double.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out z) && z >= 1.0 && z <= 32.0) s.Zoom = z;
                        s.Auto = p[6] != "0";
                        if (int.TryParse(p[7], out l)) s.DbLo = l;
                        if (int.TryParse(p[8], out h)) s.DbHi = h;
                    }
                    if (p.Length >= 14 && int.TryParse(p[9], out x) && int.TryParse(p[10], out y) && int.TryParse(p[11], out w) && int.TryParse(p[12], out ht))
                    {
                        s.Win = new Rectangle(x, y, w, ht);
                        s.WinOpen = p[13] == "1";
                    }
                    if (s.Mode <= 1) s.Mode = brickSliceSideband(s.FreqMHz);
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
                    s += b.FreqMHz.ToString("0.00000", CultureInfo.InvariantCulture) + "|" + b.Mode + "|" + b.Volume + "|" + b.Pan + "|" + (b.Mute ? "1" : "0")
                        + "|" + b.Zoom.ToString("0.###", CultureInfo.InvariantCulture) + "|" + (b.Auto ? "1" : "0") + "|" + b.DbLo + "|" + b.DbHi
                        + "|" + b.Win.X + "|" + b.Win.Y + "|" + b.Win.Width + "|" + b.Win.Height + "|" + (b.WinOpen ? "1" : "0") + "\n";
                File.WriteAllText(BrickSliceFile, s);
            }
            catch { }
        }

        // the button "SL 3/4": opens both windows next to each other (or closes them when both are open)
        public void brickShowSlices()
        {
            brickSlicesLoad();
            bool bothOpen = false;       // any window open (or any slice running): the button closes everything
            for (int i = 0; i < 2; i++) if ((brickSliceWins[i] != null && !brickSliceWins[i].IsDisposed && brickSliceWins[i].Visible) || brickSlices[i].On) bothOpen = true;
            if (bothOpen)
            {
                // the button closes both windows and switches the slices off with them
                for (int i = 0; i < 2; i++)
                {
                    brickSlices[i].WinOpen = false; if (brickSliceWins[i] != null && !brickSliceWins[i].IsDisposed && brickSliceWins[i].Visible) brickSliceWins[i].Close();
                    if (brickSlices[i].On) { brickSlices[i].On = false; brickSliceApply(brickSlices[i]); }
                }
                brickSlicesSave();
                return;
            }
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            for (int i = 0; i < 2; i++)
            {
                if (brickSliceWins[i] == null || brickSliceWins[i].IsDisposed) brickSliceWins[i] = new BrickSliceWindow(this, brickSlices[i]);
                int w = Math.Min(760, wa.Width / 2), h = 480;
                Rectangle fb = new Rectangle(Math.Max(wa.Left, Math.Min(wa.Right - w, Bounds.Left + 60 + i * (w + 8))), Math.Max(wa.Top, Math.Min(wa.Bottom - h, Bounds.Top + 100)), w, h);
                brickSliceWins[i].ShowAt(fb);
            }
            brickSlicesSave();
        }

        private bool brickSlicesRestored;
        // windows that were open at the last exit come back at the start
        private void brickSlicesRestoreWindows()
        {
            brickSlicesRestored = true;
            brickSlicesLoad();
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            for (int i = 0; i < 2; i++)
            {
                if (!brickSlices[i].WinOpen) continue;
                if (brickSliceWins[i] == null || brickSliceWins[i].IsDisposed) brickSliceWins[i] = new BrickSliceWindow(this, brickSlices[i]);
                int w = Math.Min(760, wa.Width / 2), h = 480;
                brickSliceWins[i].ShowAt(new Rectangle(Math.Max(wa.Left, Math.Min(wa.Right - w, Bounds.Left + 60 + i * (w + 8))), Math.Max(wa.Top, Math.Min(wa.Bottom - h, Bounds.Top + 100)), w, h));
            }
        }

        // the button SL 3/4 is lit while the slice windows are open and a slice runs
        private void brickSliceButtonSync()
        {
            if (chkSlices == null) return;
            bool open = false, run = false;
            for (int i = 0; i < 2; i++)
            {
                if (brickSliceWins[i] != null && !brickSliceWins[i].IsDisposed && brickSliceWins[i].Visible) open = true;
                if (brickSlices[i].On) run = true;
            }
            bool lit = open && run;
            if (chkSlices.Checked != lit) chkSlices.Checked = lit;
        }

        internal void brickSlicesShutdown()
        {
            for (int i = 0; i < 2; i++)
                if (brickSliceWins[i] != null && !brickSliceWins[i].IsDisposed && brickSliceWins[i].Visible && brickSliceWins[i].WindowState == FormWindowState.Normal)
                    brickSlices[i].Win = brickSliceWins[i].Bounds;
            if (brickSlicesLoaded) brickSlicesSave();
            for (int i = 0; i < 2; i++)
            {
                try { if (brickSliceWins[i] != null && !brickSliceWins[i].IsDisposed) { brickSliceWins[i].Dispose(); } } catch { }
                try { cmaster.SetRunPanadapter(brickSlices[i].Stream, false); cmaster.SetSliceMix(i, 0); } catch { }
            }
        }

        // called from UpdateDDCs: adds the DDCs of the running slices (Protocol 2, four-DDC board)
        private void brickSliceDdcs(ref int ddcEnable, int[] rate)
        {
            BrickSliceKinds kind = BrickSliceKind;
            if (kind == BrickSliceKinds.None) return;
            // on the ANAN-100D class DDC0 / DDC1 carry diversity and the PureSignal feedback: the slices step aside then
            bool busy = kind == BrickSliceKinds.Angelia && (Diversity2 || (_mox && psform.PSEnabled));
            foreach (BrickSlice b in brickSlices)
            {
                bool was = b.Blocked;
                b.Blocked = b.On && busy;
                if (was && !b.Blocked) b.NeedFreq = true;
                if (!b.On || b.Blocked) continue;
                ddcEnable |= 1 << b.Ddc;
                rate[b.Ddc] = kind == BrickSliceKinds.Hermes4 && rate[0] != 0 ? rate[0] : SampleRateRX1;    // Brick2 4rx: one rate for all DDCs, the one of DDC0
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
                case 1: mode = DSPMode.USB; lo = 100; hi = b.FtWide ? 3100 : 2900; break;
                case 2: mode = DSPMode.CWL; lo = -BrickSlicePitch - 250; hi = -BrickSlicePitch + 250; break;
                case 3: mode = DSPMode.CWU; lo = BrickSlicePitch - 250; hi = BrickSlicePitch + 250; break;
                case 4: mode = DSPMode.AM; lo = -4500; hi = 4500; break;
                case 5: mode = DSPMode.SAM; lo = -4500; hi = 4500; break;
                default: mode = DSPMode.FM; lo = -8000; hi = 8000; break;
            }
            b.FLo = lo; b.FHi = hi;
            int ch = b.Chan;
            WDSP.SetRXAMode(ch, mode);
            WDSP.SetRXABandpassFreqs(ch, lo, hi);
            WDSP.RXANBPSetFreqs(ch, lo, hi);
            WDSP.SetRXASNBAOutputBandwidth(ch, lo, hi);
            if (mode == DSPMode.FM) WDSP.SetRXAFMDeviation(ch, 5000.0);
        }

        private void brickSliceGain(BrickSlice b)
        {
            double g = b.Mute ? 0.0 : 0.01 * b.Volume;
            bool tapped = false;
            try { tapped = KDigi.KDigiRxActive(2 + b.Index) != 0; } catch { }
            WDSP.SetRXAPanelRun(b.Chan, true);
            // while the FT8 / FT4 decoder reads the slice, WDSP's gain stays at unity and the volume is applied after the tap (as for RX1 / RX2)
            WDSP.SetRXAPanelGain1(b.Chan, tapped ? 1.0 : g);
            try { KDigi.KDigiRxSetAF(2 + b.Index, (float)(tapped ? g : 1.0)); } catch { }
            WDSP.SetRXAPanelPan(b.Chan, 0.5 + b.Pan / 200.0);
        }

        // ---- FT8 / FT4 decoding of the slices: the RX3 / RX4 buttons of the FT window (BrickFt.cs, BrickFtPane.cs) ----
        private readonly bool[] _ftSliceOn = new bool[2];
        internal bool FtSliceActive(int i) { return i >= 0 && i < 2 && _ftSliceOn[i]; }

        internal void FtSliceOn(int i, bool on)
        {
            if (i < 0 || i > 1 || _ftSliceOn[i] == on) return;
            brickSlicesLoad();
            BrickSlice b = brickSlices[i];
            if (on && !BrickSlicesAvailable) { if (_ftPane != null) _ftPane.Refresh2(); return; }
            _ftSliceOn[i] = on;
            b.FtWide = on;
            if (on)
            {
                if (!b.PreSaved) { b.PreSaved = true; b.PreFreq = b.FreqMHz; b.PreMode = b.Mode; }     // remembered, to come back to it
                b.Mode = 1;                                         // USB, the decoder wants the audio of USB
                ftSliceDial(i);
                if (!b.On) { b.On = true; brickSliceApply(b); }
                else { brickSliceFilter(b); brickSliceFreq(b); }
                _ftStatus = "Slice " + (i + 3) + " is decoded too (listen only)";
            }
            else
            {
                ftSliceRestore(i);                                  // the RX button is off: the slice goes back to where it was before FT8 / FT4
            }
            brickSlicesSave();
        }

        // gives the slice its frequency and mode from before the FT8 / FT4 window took it
        private void ftSliceRestore(int i)
        {
            BrickSlice b = brickSlices[i];
            b.FtWide = false;
            if (b.PreSaved)
            {
                b.PreSaved = false;
                b.Mode = b.PreMode;
                brickSliceSetFreq(b, b.PreFreq, false);
            }
            try { brickSliceFilter(b); } catch { }
            try { BeginInvoke(new Action(() => brickSliceGain(b))); } catch { }
            brickSlicesSave();
        }

        // the slice on the FT8 / FT4 dial frequency of the band it is on
        private void ftSliceDial(int i)
        {
            try
            {
                BrickSlice b = brickSlices[i];
                Band band = BandByFreq(b.FreqMHz, -1, current_region);
                double[] f;
                if (brickDigiFreq.TryGetValue(band, out f)) brickSliceSetFreq(b, f[_ftMode == "FT4" ? 1 : 0], false);
            }
            catch { }
        }

        private void ftSliceDialAll()
        {
            for (int i = 0; i < 2; i++) if (_ftSliceOn[i]) { ftSliceDial(i); brickSlicesSave(); }
        }

        // the FT window closes: the slices stay as they are but are no longer decoded
        private void ftSliceRelease()
        {
            for (int i = 0; i < 2; i++)
            {
                if (!_ftSliceOn[i]) continue;
                _ftSliceOn[i] = false;
                ftSliceRestore(i);                                  // the FT8 / FT4 window closes: the slice goes back to its frequency
            }
        }

        private void brickSliceFreq(BrickSlice b)
        {
            if (!b.On || b.Blocked || !BrickSlicesAvailable) return;
            NetworkIO.VFOfreq(b.Ddc, brickSliceDdcMHz(b), 0);
        }

        // amateur bands: name, lower edge, upper edge, starting frequency (MHz)
        internal static readonly string[] BrickSliceBandNames = { "160 m", "80 m", "60 m", "40 m", "30 m", "20 m", "17 m", "15 m", "12 m", "10 m", "6 m" };
        private static readonly double[][] BrickSliceBandData =
        {
            new[] { 1.800, 2.000, 1.850 }, new[] { 3.500, 4.000, 3.700 }, new[] { 5.250, 5.450, 5.357 }, new[] { 7.000, 7.300, 7.100 },
            new[] { 10.100, 10.150, 10.120 }, new[] { 14.000, 14.350, 14.200 }, new[] { 18.068, 18.168, 18.100 }, new[] { 21.000, 21.450, 21.200 },
            new[] { 24.890, 24.990, 24.950 }, new[] { 28.000, 29.700, 28.500 }, new[] { 50.000, 54.000, 50.150 }
        };

        internal static int brickSliceBandOf(double mhz)
        {
            for (int i = 0; i < BrickSliceBandData.Length; i++)
                if (mhz >= BrickSliceBandData[i][0] && mhz <= BrickSliceBandData[i][1]) return i;
            return -1;
        }

        // the usual sideband: LSB below 10 MHz, USB from 10 MHz up and on 60 m
        internal static int brickSliceSideband(double mhz)
        {
            if (mhz >= 5.25 && mhz <= 5.45) return 1;
            return mhz < 10.0 ? 0 : 1;
        }

        internal void brickSliceSetBand(BrickSlice b, int band)
        {
            if (band < 0 || band >= BrickSliceBandData.Length) return;
            double f = b.BandMem[band] > 0 ? b.BandMem[band] : BrickSliceBandData[band][2];
            brickSliceSetFreq(b, f);
        }

        internal void brickSliceSetFreq(BrickSlice b, double mhz, bool saveNow = true)
        {
            mhz = Math.Max(0.01, Math.Min(55.0, mhz));
            b.FreqMHz = mhz;
            int band = brickSliceBandOf(mhz);
            if (band >= 0) b.BandMem[band] = mhz;
            // LSB / USB follow the band; other modes (CW, AM, FM ...) are the user's choice and stay
            if (b.Mode <= 1 && !b.FtWide)
            {
                int sb = brickSliceSideband(mhz);
                if (sb != b.Mode) { b.Mode = sb; brickSliceFilter(b); }
            }
            brickSliceFreq(b);
            if (saveNow) brickSlicesSave();
        }

        internal void brickSliceToggle(BrickSlice b)
        {
            b.On = !b.On;
            brickSliceApply(b);
        }

        // full set up of a slice that was switched on / changed mode
        private unsafe void brickSliceApply(BrickSlice b)
        {
            if (!BrickSlicesAvailable) { b.On = false; return; }
            int rate = SampleRateRX1 > 0 ? SampleRateRX1 : 48000;
            if (b.On)
            {
                cmaster.SetXcmInrate(b.Stream, rate);
                b.AppliedRate = rate;
                cmaster.SetSliceMix(b.Index, 1);            // the audio is added to RX1 (VAC 1 and the main output), no mixer input of its own
                brickSliceFilter(b);
                WDSP.SetRXAAGCMode(b.Chan, AGCMode.MED);
                WDSP.SetRXAAGCTop(b.Chan, 80.0);
                brickSliceGain(b);
                UpdateDDCs(rx2_enabled);                    // enables the DDC and sets its rate
                brickSliceFreq(b);
                b.Silenced = _mox;
                WDSP.SetChannelState(b.Chan, 1, 0);          // always running: while transmitting the audio is silenced smoothly in pipe.c (a channel state switch clicked)
                WDSP.SetChannelState(b.Chan + 1, 0, 0);     // no sub-receiver
            }
            else
            {
                cmaster.SetSliceMix(b.Index, 0);
                WDSP.SetChannelState(b.Chan, 0, 1);
                UpdateDDCs(rx2_enabled);
            }
        }

        // the slices are mixed into the RX1 audio after WDSP, so the MUTE button (and "mute all", right click) has to silence them itself
        internal void brickSliceMuteSync()
        {
            try { cmaster.SetSliceMute(chkMUT != null && (chkMUT.Checked || brickMuteAll) ? 1 : 0); } catch { }
        }

        // from brickTick: follows TX (slices are silent while transmitting) and a change of the RX1 rate
        private unsafe void brickSliceTick()
        {
            brickSliceMuteSync();
            if (!brickSlicesRestored && !initializing && Visible) brickSlicesRestoreWindows();
            if (!brickSlicesLoaded) return;
            bool avail = BrickSlicesAvailable;
            foreach (BrickSlice b in brickSlices)
            {
                if (!b.On) continue;
                if (!avail) { b.On = false; continue; }     // radio changed
                if (b.NeedFreq && !b.Blocked) { b.NeedFreq = false; brickSliceFreq(b); }
                if (_mox != b.Silenced)
                {
                    b.Silenced = _mox;
                    // the channel keeps running; pipe.c silences the audio smoothly (SetSliceTx)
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
    }
}
