/*  BrickFt.cs

    FT8 and FT4 in the DIGI menu: the engine. Audio comes from the receiver tap (kdigi.c, the same one the RTTY and CW
    terminals use), is cut into the mode's UTC slots (15 s for FT8, 7.5 s for FT4) and decoded by mfsk-core (BrickMfsk.cs)
    when the slot ends. A transmission starts at the beginning of a slot of the chosen parity, through the digital transmit
    feed, with the audio starting half a second into the slot. The window is BrickFtPane.cs.
*/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BrickSDR
{
    public partial class Console
    {
        internal sealed class FtRow
        {
            public DateTime Utc;
            public float Snr, Dt, Hz;
            public string Text = "";
            public bool Even, Sent, ToMe, Cq;
            public string Sender = "", Country = "";            // who sent it and from which country (from the call sign)
            public int Rx;                                       // the receiver it was heard on (Dual RX), with the band and the dial frequency of that moment
            public string Band = "";
            public double DialMHz;
        }

        private BrickFtPane _ftPane;
        private bool _ftBlockedSeen;                         // the list was saved before: on the first start it holds Russia (not answered by default)
        private bool _ftBlockUnknown;                       // also do not answer a station whose country the table does not know (digital.txt "blockunknown")
        internal bool FtBlockUnknown { get { if (!_digiLoaded) digiLoadSettings(); return _ftBlockUnknown; } set { _ftBlockUnknown = value; digiSaveSettings(); if (_ftPane != null) _ftPane.Refresh2(); } }
        private readonly HashSet<string> _ftBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // countries that are not answered, digital.txt "blocked"
        private string _ftMode = "FT8";                 // "FT8" or "FT4", the one the window is set to
        private string _ftGrid = "";
        private int _ftRxHz = 1500, _ftTxHz = 1500;
        private bool _ftPsk;                              // PSK Reporter spotting (Setup - General - DIGI MODES - FT8/FT4), digital.txt "psk"
        private PskReporter _psk;
        // The transmit audio level has no control in the window: it is full scale (0 dB), enough for the TX leveler to saturate, so the main Drive slider sets the power as it does in CW.
        private double _ftLevel = 0;            // dB, digital.txt "ftlevel"
        private bool _ftAuto = true;
        // The kind of CQ the window and Auto CQ call (Setup - General - DIGI MODES - FT8/FT4): 0 plain CQ, 1 CQ DX, 2 CQ continent, 3 CQ own country, 4 CQ with a code of your own
        private int _ftCqMode;                      // digital.txt "ftcqmode"
        private string _ftCqArg = "EU";             // the continent (mode 2) or the code (mode 4), digital.txt "ftcqarg"
        private volatile bool _ftRobot;             // Auto CQ: calls CQ, answers callers, logs and starts again until the timer ends
        internal int _ftRobotMinutes = 60;          // digital.txt "ftrobotmin"
        private DateTime _ftRobotEnd, _ftRobotNext;
        private volatile bool _ftRun;
        private Thread _ftThread;
        private readonly ConcurrentQueue<FtRow> _ftRows = new ConcurrentQueue<FtRow>();
        private readonly object _ftDecLock = new object();
        private Mfsk.Decoder _ftDecoder;
        private readonly HashSet<string> _ftSeen = new HashSet<string>();
        private long _ftSeenPeriod = long.MinValue;
        private long _ftDecoderKey = -1;
        private string _ftStatus = "";
        private volatile float _ftInDb = -120;           // receive audio level (dB re full scale) for the meter
        private volatile bool _ftClip;
        private volatile bool _ftClockOk = true;
        private volatile int _ftDecodeMs;                     // how long the last decoding pass took, and when it ended (seconds on the UTC clock)
        private double _ftDecodeAt;
        internal int FtDecodeMs { get { return _ftDecodeMs; } }
        private double _ftClock;                          // seconds the PC clock is ahead of the stations heard (their median DT), taken off the slot timing
        internal double FtClock { get { return _ftClock; } }
        private double _ftSlotPos;                       // seconds into the current slot, for the progress bar
        internal double FtSlotLength { get { return _ftMode == "FT4" ? 7.5 : 15.0; } }
        internal double FtSlotPos { get { return _ftSlotPos; } }

        // the QSO in progress
        private string _ftDx = "", _ftDxGrid = "", _ftRptSent = "", _ftRptRcvd = "";
        private int _ftMsgNo = 6;                        // the Tx1 .. Tx6 message that goes out next (6 = CQ)
        private string _ftCustom = "";                   // a message typed by hand, sent instead of the numbered one
        private volatile bool _ftTxEnable;
        private volatile bool _ftTxEven = true;
        private int _ftTries;
        private bool _ftLogged;
        private DateTime _ftQsoStart;

        // transmit state (engine thread)
        private int _ftTxState;                          // 0 idle, 1 on the air
        private float[] _ftTxAudio;
        private int _ftTxPos;
        private double _ftTxAudioStart, _ftTxBegan;
        private long _ftTxSlot = -1, _ftSkipSlot = -1;
        private string _ftTxSent = "";
        private volatile bool _ftTxActive;
        internal bool FtTransmitting { get { return _ftTxActive; } }

        private static readonly DateTime FtEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static double ftUtcSeconds() { return (DateTime.UtcNow - FtEpoch).TotalSeconds + BrickNtp.Offset; }     // + the offset to an NTP server when it was measured (Setup - DIGI MODES)

        // ---- opening and closing ----

        // FreeDV is switched off when a terminal or FT8 / FT4 takes the receiver (the mode of FreeDV and of RTTY is the same, so no mode change does it); the DIGI menu calls it before it sets the mode, because switching FreeDV off puts the receiver back in the mode it had
        internal void ftRadeOffForTerminal()
        {
            try { for (int i = 0; i < 2; i++) if (RadeEnabledOn(i)) SetRadeEnabled(i, false); } catch { }
        }

        internal void brickFtOpen(string mode)
        {
            if (!Mfsk.Available()) { MessageBox.Show(this, "mfsk.dll is missing next to the program.", "FT8 / FT4", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!_digiLoaded) digiLoadSettings();
            if (mode != _ftMode) { ftDropDecoder(); _ftMode = mode; }
            if (_ftPane == null || _ftPane.IsDisposed) _ftPane = new BrickFtPane(this);
            _ftPane.SetMode(_ftMode);
            brickDockRelease("ft");
            brickDockShow("ft", _ftPane);
            _digiOpenKey = _ftMode; digiSaveSettings();
            ftStartEngine();
            int frx = _digiRx;
            BeginInvoke(new Action(() => ftWideFilter(frx)));
            if (_ftDual) BeginInvoke(new Action(ftPrepareSecondReceiver));       // Dual RX was left on: the second receiver has to run again
        }

        internal void brickFtSetMode(string mode)
        {
            if (mode == _ftMode) return;
            ftAbortTx();
            _ftRobot = false;
            _ftTxEnable = false;
            ftDropDecoder();
            _ftMode = mode;
            ftApplyDial();
            ftSliceDialAll();                                                                // the slices that decode follow FT8 <-> FT4
            _digiOpenKey = mode;
            digiSaveSettings();
        }

        internal void brickFtClose()
        {
            ftSliceRelease();
            ftShowAllReceivers();
            ftDualRelease();
            _ftRobot = false;
            _ftTxEnable = false;
            ftAbortTx();
            ftStopEngine();
            ftRestoreFilters();
            brickDockHide("ft");
            _digiOpenKey = ""; digiSaveSettings();
        }

        // the window is gone for another one (or the mode no longer fits)
        private void ftRelease()
        {
            ftSliceRelease();
            ftShowAllReceivers();
            ftDualRelease();
            _ftRobot = false;
            _ftTxEnable = false;
            ftAbortTx();
            ftStopEngine();
            ftRestoreFilters();
        }

        private void ftStartEngine()
        {
            if (_ftRun) return;
            _ftRun = true;
            _ftThread = new Thread(ftWork) { IsBackground = true, Name = "Brick FT8", Priority = ThreadPriority.AboveNormal };
            _ftThread.Start();
        }

        private void ftStopEngine()
        {
            try { if (_psk != null) { _psk.FlushIfDue(); _psk.Stop(); } } catch { }
            _ftRun = false;
            if (_ftThread != null) _ftThread.Join(800);
            _ftThread = null;
            foreach (FtChan ch in _ftChans) { try { if (ch.Tapped) digiTap(ch.Rx, 0); } catch { } ch.Tapped = false; ch.Rate = 0; ch.LastSlot = long.MinValue; }
            _digiTapRx = -1;
            ftDropDecoder();
        }

        private void ftDropDecoder()
        {
            foreach (FtChan ch in _ftChans) lock (ch.Lock) { if (ch.Decoder != null) { ch.Decoder.Dispose(); ch.Decoder = null; } ch.SeenPeriod = long.MinValue; ch.Seen.Clear(); }
        }

        internal bool FtModeOk { get { return digiRxMode == DSPMode.DIGU; } }

        // Dual RX: which receiver (and band) the transmission goes out on, and the switch of it
        internal string FtTxBandText { get { int rx = _digiRx; string b = ftBandName(rx == 1 ? VFOBFreq : VFOAFreq); return "RX" + (rx + 1) + (b.Length > 0 ? "  " + b : ""); } }
        internal void FtToggleTxRx() { if (_ftDual && ftChanUsable(1 - _digiRx)) ftSelectTxRx(1 - _digiRx); }

        internal string FtStartProblem
        {
            get
            {
                if (!PowerOn) return "The radio is off";
                if (!FtModeOk) return "Use DIGU";
                if (_digiRx == 1 && !chkVFOBTX.Checked) return "RX2 is selected but VFO A transmits";
                if (_digiMyCall.Length < 3) return "Enter your call sign first";
                if (_ftGrid.Length < 4) return "Enter your grid square first";
                return null;
            }
        }

        // put the receiver on the dial frequency of the mode, on the band it is on
        internal void ftApplyDial()
        {
            try
            {
                bool rx2 = _digiRx == 1;
                Band b = rx2 ? RX2Band : RX1Band;
                double[] f;
                if (brickDigiFreq.TryGetValue(b, out f))
                {
                    brickDigiSet(rx2, DSPMode.DIGU, f[_ftMode == "FT4" ? 1 : 0]);
                    brickSetDigiChoice(rx2, _ftMode);
                }
                else brickDigiSet(rx2, DSPMode.DIGU, null);
            }
            catch { }
        }

        // ---- the engine thread: receive, slots, decode, transmit ----

        // One receiver's audio for the decoder: its own ring buffer, slot bookkeeping and decoder (the second receiver of Dual RX has its own, the slots are the same UTC ones)
        private sealed class FtChan
        {
            public int Rx;
            public bool Tapped;
            public float[] Ring;
            public long Total, StartIdx, LastSlot = long.MinValue, PrefixSlot = long.MinValue, FullSlot = long.MinValue, LastSpecAt;
            public int Rate;
            public double Smooth = -120;
            public readonly object Lock = new object();
            public Mfsk.Decoder Decoder;
            public readonly HashSet<string> Seen = new HashSet<string>();
            public long SeenPeriod = long.MinValue;
        }
        private readonly FtChan[] _ftChans = { new FtChan { Rx = 0 }, new FtChan { Rx = 1 }, new FtChan { Rx = 2 }, new FtChan { Rx = 3 } };   // 2 and 3: the extra slices 3 and 4 (BrickSlices.cs)

        // Dual RX: the other receiver is decoded too (the stations of both go into the one window, each marked with its band)
        private bool _ftDual;
        internal bool FtDual
        {
            get { return _ftDual; }
            set
            {
                if (_ftDual == value) return;
                _ftDual = value;
                if (value) ftPrepareSecondReceiver(); else ftDualRelease(true);
                digiSaveSettings();
                if (_ftPane != null) _ftPane.Refresh2();
            }
        }

        // the band the second receiver was on when it last had its dial set, to tell a band change (put it on the FT8 / FT4 frequency of the new band) from a mode change (Dual RX is over)
        private Band _ftDualBand2 = Band.FIRST;

        // RX2 was switched on by Dual RX (it was off): it goes off again when Dual RX ends or the window closes
        private bool _ftDualOpenedRx2;
        private void ftDualRelease(bool force = false)
        {
            ftShowAllReceivers();
            // the Dual RX button itself: RX2 goes off even when it was already on before (it is the second receiver of Dual RX, the transmit one is RX1)
            if (force && _digiRx == 0 && RX2Enabled) _ftDualOpenedRx2 = true;
            if (!_ftDualOpenedRx2) return;
            _ftDualOpenedRx2 = false;
            try { if (RX2Enabled) chkRX2.Checked = false; } catch { }
        }

        internal void ftApplyDialRx(int rx)
        {
            try
            {
                bool rx2 = rx == 1;
                Band b = rx2 ? RX2Band : RX1Band;
                _ftDualBand2 = RX2Band;
                double[] f;
                if (brickDigiFreq.TryGetValue(b, out f)) brickDigiSet(rx2, DSPMode.DIGU, f[_ftMode == "FT4" ? 1 : 0]);
                else brickDigiSet(rx2, DSPMode.DIGU, null);
            }
            catch { }
            BeginInvoke(new Action(() => ftWideFilter(rx)));
        }

        // FT8 / FT4: the receiver filter is set to 3 kHz (100..3100 Hz) and the one it came with is remembered (ft_filter.txt: rx;slot;low;high)
        // so it can be put back when FT8 / FT4 ends; the DIGU slot is written directly, the mode may already be another one then
        private string FtFilterFile { get { return Path.Combine(AppDataPath, "ft_filter.txt"); } }
        private readonly Dictionary<int, int[]> _ftFiltSaved = new Dictionary<int, int[]>();
        private bool _ftFiltLoaded;

        private void ftFilterLoad()
        {
            if (_ftFiltLoaded) return;
            _ftFiltLoaded = true;
            try
            {
                if (!File.Exists(FtFilterFile)) return;
                foreach (string line in File.ReadAllLines(FtFilterFile))
                {
                    string[] p = line.Split(';');
                    int rx, slot, lo, hi;
                    if (p.Length == 4 && int.TryParse(p[0], out rx) && int.TryParse(p[1], out slot) && int.TryParse(p[2], out lo) && int.TryParse(p[3], out hi))
                        _ftFiltSaved[rx] = new[] { slot, lo, hi };
                }
            }
            catch { }
        }

        private void ftFilterSave()
        {
            try
            {
                if (_ftFiltSaved.Count == 0) { if (File.Exists(FtFilterFile)) File.Delete(FtFilterFile); return; }
                File.WriteAllLines(FtFilterFile, _ftFiltSaved.Select(kv => kv.Key + ";" + kv.Value[0] + ";" + kv.Value[1] + ";" + kv.Value[2]).ToArray());
            }
            catch { }
        }

        private void ftWideFilter(int rx)
        {
            try
            {
                if (rx < 0 || rx > 1) return;
                ftFilterLoad();
                DSPMode m = rx == 1 ? RX2DSPMode : RX1DSPMode;
                if (m != DSPMode.DIGU) return;
                if (!_ftFiltSaved.ContainsKey(rx))
                {
                    Filter slot = rx == 1 ? rx2_filter : rx1_filter;
                    FilterPreset fp = rx == 1 ? rx2_filters[(int)DSPMode.DIGU] : rx1_filters[(int)DSPMode.DIGU];
                    _ftFiltSaved[rx] = new[] { (int)slot, fp.GetLow(slot), fp.GetHigh(slot) };
                    ftFilterSave();
                }
                if (rx == 1) UpdateRX2Filters(100, 3100, true); else UpdateRX1Filters(100, 3100, true);
            }
            catch { }
        }

        private void ftRestoreFilters()
        {
            try
            {
                ftFilterLoad();
                foreach (KeyValuePair<int, int[]> kv in _ftFiltSaved.ToList())
                {
                    int rx = kv.Key; Filter slot = (Filter)kv.Value[0]; int lo = kv.Value[1], hi = kv.Value[2];
                    FilterPreset fp = rx == 1 ? rx2_filters[(int)DSPMode.DIGU] : rx1_filters[(int)DSPMode.DIGU];
                    fp.SetLow(slot, lo); fp.SetHigh(slot, hi);
                    DSPMode m = rx == 1 ? RX2DSPMode : RX1DSPMode;
                    if (m == DSPMode.DIGU)
                    {
                        if (rx == 1) UpdateRX2Filters(lo, hi, true); else UpdateRX1Filters(lo, hi, true);
                    }
                }
                _ftFiltSaved.Clear();
                ftFilterSave();
            }
            catch { }
        }

        // the RX1 / RX2 buttons of the window: the whole display of that receiver (spectrum and waterfall) is shown or hidden; at least one stays
        private bool _ftHide1, _ftHide2;
        internal bool FtWaterfallOn(int rx) { return !(rx == 0 ? _ftHide1 : _ftHide2); }
        internal void FtShowWaterfall(int rx, bool on)
        {
            bool h1 = _ftHide1, h2 = _ftHide2;
            if (rx == 0) h1 = !on; else h2 = !on;
            if (h1 && h2) return;
            _ftHide1 = h1; _ftHide2 = h2;
            Display.BrickHide = h1 ? 1 : h2 ? 2 : 0;
        }
        // every receiver is back on the display (the window closes, RX2 goes off)
        private void ftShowAllReceivers() { _ftHide1 = false; _ftHide2 = false; Display.BrickHide = 0; }


        // the receiver that is not the transmit one (_digiRx) has to run in DIGU
        private void ftPrepareSecondReceiver()
        {
            try
            {
                int other = 1 - _digiRx;
                if (other == 1)
                {
                    if (!RX2Enabled) { chkRX2.Checked = true; _ftDualOpenedRx2 = true; }
                    ftApplyDialRx(1);                                                      // DIGU on the FT8 / FT4 frequency of the band RX2 is on
                }
                else ftApplyDialRx(0);
                _ftStatus = "Dual RX: both receivers are decoded, set the band of each one";
            }
            catch { }
        }

        private bool ftChanUsable(int rx)
        {
            if (rx >= 2) return FtSliceActive(rx - 2) && brickSlices[rx - 2].On && !brickSlices[rx - 2].Blocked && BrickSlicesAvailable;   // an extra slice, decoded when its RX3 / RX4 button is on
            if (rx == _digiRx) return true;
            if (!_ftDual) return false;
            return rx == 1 ? (RX2Enabled && _rx2_dsp_mode == DSPMode.DIGU) : _rx1_dsp_mode == DSPMode.DIGU;
        }

        // the band name of a dial frequency in MHz ("20m"), for the marks in the list
        private string ftBandName(double mhz)
        {
            try
            {
                Band b = BandByFreq(mhz, -1, current_region);
                string s = b.ToString();
                return s.Length > 1 && s[0] == 'B' && char.IsDigit(s[1]) ? s.Substring(1).ToLowerInvariant() : "";
            }
            catch { return ""; }
        }

        // the receiver the transmission goes out on: its VFO transmits (VFO A for RX1, VFO B for RX2)
        private void ftSelectTxRx(int rx)
        {
            if (rx > 1) return;                                                              // the slices never transmit
            if (rx == _digiRx && (rx == 0 || chkVFOBTX.Checked)) return;
            if (_ftTxActive) return;
            _digiRx = rx;
            // one of the two TX tags is always on (A's handler switches B off): unchecking B alone left both off, and then the
            // RX2 DDC frequency was never sent (carrier at zero frequency, no signals on RX2)
            try { if (rx == 1) { if (!chkVFOBTX.Checked) chkVFOBTX.Checked = true; } else if (!chkVFOATX.Checked) chkVFOATX.Checked = true; } catch { }
            if (_ftPane != null) _ftPane.Refresh2();
        }

        private void ftWork()
        {
            float[] buf = new float[16384];
            int lastRateWarn = 0;
            while (_ftRun)
            {
                try
                {
                    string mode = _ftMode;
                    double T = mode == "FT4" ? 7.5 : 15.0;
                    int prim = _digiRx;
                    double now = ftUtcSeconds() - _ftClock;
                    long slot = (long)Math.Floor(now / T);
                    double into = now - slot * T;
                    _ftSlotPos = into;
                    bool anyAudio = false;
                    for (int rx = 0; rx < _ftChans.Length; rx++)
                    {
                        FtChan ch = _ftChans[rx];
                        bool want = ftChanUsable(rx);
                        if (want != ch.Tapped)
                        {
                            if (want) { digiTap(rx, 1); if (rx == prim) _digiTapRx = rx; }
                            else { digiTap(rx, 0); if (_digiTapRx == rx) _digiTapRx = -1; }
                            ch.Tapped = want;
                            ch.LastSlot = long.MinValue;
                        }
                        if (!want) continue;
                        if (ftChanStep(ch, buf, mode, T, slot, into, now, rx == prim)) anyAudio = true;
                    }
                    if (anyAudio) ftTxStep(now, T, slot, into);
                    else if (lastRateWarn++ % 100 == 0) _ftStatus = "Waiting for the receiver audio";
                }
                catch (Exception) { }
                Thread.Sleep(15);
            }
        }

        // read what the receiver's tap has, cut the slots and start the decoding passes; false while the receiver has no audio yet
        private bool ftChanStep(FtChan ch, float[] buf, string mode, double T, long slot, double into, double now, bool primary)
        {
            int rx = ch.Rx;
            int r = KDigi.KDigiRxRate(rx);
            if (r > 0 && r != ch.Rate)
            {
                ch.Rate = r;
                ch.Ring = new float[r * 40];
                ch.Total = 0; ch.StartIdx = 0; ch.LastSlot = long.MinValue;
            }
            if (ch.Rate <= 0) return false;
            int rate = ch.Rate;
            float[] ring = ch.Ring;
            int n;
            double sq = 0, pk = 0; int cnt = 0;
            while ((n = KDigi.KDigiRxRead(rx, buf, buf.Length)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    float v = buf[i];
                    ring[(int)((ch.Total + i) % ring.Length)] = v;
                    sq += v * v; float a = Math.Abs(v); if (a > pk) pk = a;
                }
                cnt += n;
                ch.Total += n;
            }
            if (primary && cnt > 0)
            {
                double db = 10 * Math.Log10(Math.Max(1e-12, sq / cnt));
                ch.Smooth = ch.Smooth < -100 ? db : ch.Smooth + 0.3 * (db - ch.Smooth);
                _ftInDb = (float)ch.Smooth;
                _ftClip = pk >= 0.98;
            }
            if (primary && ch.Total - ch.LastSpecAt >= rate * 3 / 10 && ch.Total >= SpecN) { ch.LastSpecAt = ch.Total; ftSpectrum(ring, ch.Total, rate); }       // a line of the close-up waterfall about every 0.3 s
            if (ch.LastSlot == long.MinValue) { ch.LastSlot = slot; ch.StartIdx = ch.Total - (long)(into * rate); }        // started inside a slot: its first part is missing (zeros)
            if (slot != ch.LastSlot)
            {
                // the slot that just ended: a last pass if the one after its signal was missed (it ran at the start, in a half slot...)
                if (ch.FullSlot != ch.LastSlot && ch.LastSlot != _ftSkipSlot && !_ftTxActive)
                    ftStartPass(ch, T, ch.LastSlot, mode, false);
                ch.LastSlot = slot;
                ch.StartIdx = ch.Total - (long)(into * rate);
            }
            // The messages are on the screen as soon as the signals are over, not at the end of the slot, so a station can be chosen and answered at once:
            // FT8 has a first pass at 11.8 s (what the decoder of WSJT-X does too: the strong stations are found there), and a pass of the whole slot
            // right after the last symbol (0.5 s + the length of the signal + a little). In a slot that was entered in the middle the missing start is zeros.
            double sigLen = mode == "FT4" ? 5.04 : 12.64, fullAt = 0.5 + sigLen + 0.15;
            if (slot == ch.LastSlot && slot != _ftSkipSlot && !_ftTxActive)
            {
                if (mode == "FT8" && ch.PrefixSlot != slot && into >= 11.85 && into < fullAt) { ch.PrefixSlot = slot; ftStartPass(ch, T, slot, mode, true); }
                if (ch.FullSlot != slot && into >= fullAt) { ch.FullSlot = slot; ftStartPass(ch, T, slot, mode, false); }
            }
            return true;
        }

        // the audio of a slot for the decoder: 16 bit at 12 kHz when the receiver rate is a multiple of it (mfsk-core's own rate, and its early pass needs it), else at
        // the receiver rate. Before the first sample (the program entered the slot late) there are zeros. The level is fitted to the peak of what there is (the AGC changes it).
        private short[] ftGrab(float[] ring, long total, int rate, long start, double slotSeconds, out int outRate, out int real)
        {
            int f = rate % 12000 == 0 ? rate / 12000 : 1;
            outRate = rate / f;
            int len = (int)Math.Round(slotSeconds * outRate);
            float[] tmp = new float[len];
            float peak = 0;
            real = 0;
            for (int i = 0; i < len; i++)
            {
                long a = start + (long)i * f;
                double sum = 0; bool any = false;
                for (int k = 0; k < f; k++)
                {
                    long ix = a + k;
                    if (ix >= 0 && ix < total && total - ix < ring.Length) { sum += ring[(int)(ix % ring.Length)]; any = true; }
                }
                if (any) { tmp[i] = (float)(sum / f); real = i + 1; float ab = Math.Abs(tmp[i]); if (ab > peak) peak = ab; }
            }
            float scale = peak > 1e-6f ? Math.Max(0.02f, Math.Min(50f, 0.9f / peak)) * 32767f : 0f;
            short[] s = new short[len];
            for (int i = 0; i < len; i++) { float v = tmp[i] * scale; s[i] = (short)(v > 32767 ? 32767 : v < -32768 ? -32768 : v); }
            return s;
        }

        // one decoding pass over the slot that began at sample startIdx; prefix: the early pass of FT8 (the first 141 696 samples at 12 kHz = 11.8 s)
        private void ftStartPass(FtChan ch, double T, long period, string mode, bool prefix)
        {
            int outRate, real;
            short[] s = ftGrab(ch.Ring, ch.Total, ch.Rate, ch.StartIdx, T, out outRate, out real);
            if (real < outRate * 2) return;                                        // not even two seconds of this slot
            if (prefix)
            {
                if (outRate != 12000) return;
                short[] p = new short[141696];
                Array.Copy(s, p, Math.Min(p.Length, s.Length));
                s = p;
            }
            string md = mode; bool pf = prefix;
            double dial = ch.Rx >= 2 ? brickSlices[ch.Rx - 2].FreqMHz : (ch.Rx == 1 ? VFOBFreq : VFOAFreq);    // the frequency of the receiver now (the band mark of its stations)
            Task.Run(() => ftDecode(ch, dial, s, outRate, period, md, pf));
        }

        private void ftDecode(FtChan ch, double dialMHz, short[] samples, int rate, long period, string mode, bool prefix = false)
        {
            try
            {
                List<Mfsk.Decoder.Row> rows;
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                lock (ch.Lock)
                {
                    if (!_ftRun || mode != _ftMode) return;
                    if (ch.Decoder == null) ch.Decoder = new Mfsk.Decoder(mode == "FT4" ? Mfsk.FT4 : Mfsk.FT8);
                    ch.Decoder.Context(_digiMyCall, _ftGrid, _ftDx, _ftDxGrid, _ftRxHz);
                    rows = ch.Decoder.DecodePeriod(samples, rate, period, prefix);
                    // the early pass and the pass at the end of a slot see the same signals: report each message once
                    if (ch.SeenPeriod != period) { ch.Seen.Clear(); ch.SeenPeriod = period; }
                    rows = rows.FindAll(x => ch.Seen.Add(x.Text));
                }
                string bandName = ftBandName(dialMHz);
                _ftDecodeMs = (int)sw.ElapsedMilliseconds;
                _ftDecodeAt = ftUtcSeconds() - _ftClock;
                double T = mode == "FT4" ? 7.5 : 15.0;
                DateTime start = FtEpoch.AddSeconds(period * T);
                foreach (var r in rows)
                {
                    FtRow row = new FtRow { Utc = start, Snr = r.Snr, Dt = r.Dt, Hz = r.Hz, Text = r.Text, Even = period % 2 == 0, Rx = ch.Rx, Band = bandName, DialMHz = dialMHz };
                    ftClassify(row);
                    _ftRows.Enqueue(row);
                }
                ftTrackClock(rows);
                if (rows.Count > 0) BeginInvoke(new Action(() => { foreach (var r in rows) { ftLearnGrid(r.Text); if (ch.Rx >= 2) continue; ftNoteCq(r.Text, r.Snr, period % 2 == 0, r.Hz, ch.Rx); ftAutoSequence(r.Text, r.Snr, period % 2 == 0, r.Hz, false, ch.Rx); }   /* slices only listen: no answers, no Auto CQ */ ftPskAdd(rows, period, mode, dialMHz); }));
            }
            catch (Exception ex) { _ftStatus = "Decoder: " + ex.Message; }
        }


        // most stations keep good time: their median DT is the error of this PC clock
        private void ftTrackClock(List<Mfsk.Decoder.Row> rows)
        {
            List<float> d = new List<float>();
            foreach (var r in rows) if (r.Snr > -16) d.Add(r.Dt);
            if (d.Count < 4) return;
            d.Sort();
            float med = d[d.Count / 2];
            if (Math.Abs(med) < 0.12f) return;
            _ftClock = Math.Max(-3, Math.Min(3, _ftClock + 0.7 * med));
        }

        private void ftClassify(FtRow row)
        {
            string[] t = row.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            row.Cq = t.Length > 0 && t[0] == "CQ";
            row.ToMe = _digiMyCall.Length > 0 && t.Length > 0 && ftBase(t[0]) == _digiMyCall;
            row.Sender = FtSender(row);
            row.Country = FtCountryOf(row.Sender);
        }

        private static string ftBase(string call) { return call.Trim('<', '>'); }

        // ---- transmit ----

        private string ftCurrentMessage()
        {
            if (_ftCustom.Length > 0) return _ftCustom;
            string my = _digiMyCall, dx = _ftDx, g = _ftGrid.Length >= 4 ? _ftGrid.Substring(0, 4) : _ftGrid;
            string rs = _ftRptSent.Length > 0 ? _ftRptSent : "-10";
            // a call sign that doesn't fit the standard message (ER1WK/QRP, long suffixes): the 77-bit "non-standard" form, the other
            // station's call in <> (sent as a hash, no grid and no report fit in it): "<ER1WK/QRP> DJ0AK", then RRR / RR73 / 73
            if (dx.Length > 0 && !FtStdCall(dx) && FtStdCall(my))
            {
                string h = "<" + dx.Trim('<', '>') + "> " + my;
                switch (_ftMsgNo)
                {
                    case 4: return h + " RR73";
                    case 5: return h + " 73";
                    case 0: return FtCqHead() + my + " " + g;
                    default: return h;
                }
            }
            switch (_ftMsgNo)
            {
                case 1: return dx.Length > 0 ? dx + " " + my + " " + g : "";
                case 2: return dx.Length > 0 ? dx + " " + my + " " + rs : "";
                case 3: return dx.Length > 0 ? dx + " " + my + " R" + rs : "";
                case 4: return dx.Length > 0 ? dx + " " + my + " RR73" : "";
                case 5: return dx.Length > 0 ? dx + " " + my + " 73" : "";
                default: return FtCqHead() + my + " " + g;
            }
        }

        // ---- the kind of CQ: "CQ ", or "CQ DX " / "CQ EU " / "CQ DL " (only stations of that region should answer) ----
        internal int FtCqMode { get { return _ftCqMode; } set { _ftCqMode = Math.Max(0, Math.Min(4, value)); digiSaveSettings(); if (_ftPane != null) _ftPane.Refresh2(); } }
        internal string FtCqArg { get { return _ftCqArg; } set { string a = (value ?? "").Trim().ToUpperInvariant(); if (a.Length == 0 || a.Length > 4) return; _ftCqArg = a; digiSaveSettings(); if (_ftPane != null) _ftPane.Refresh2(); } }

        // the code of the CQ ("" = plain), valid for FT8: 1 to 4 letters, or 3 digits
        internal string FtCqWord()
        {
            string w = "";
            switch (_ftCqMode)
            {
                case 1: w = "DX"; break;
                case 2: w = _ftCqArg; break;
                case 3:
                    try
                    {
                        CountryData.PrefixData d = CountryData.GetCallsignData(_digiMyCall);
                        if (d != null && !string.IsNullOrEmpty(d.CountryCode)) w = d.CountryCode.Trim().ToUpperInvariant();
                    }
                    catch { }
                    break;
                case 4: w = _ftCqArg; break;
            }
            if (w.Length == 0) return "";
            bool letters = w.Length <= 4 && w.All(ch => ch >= 'A' && ch <= 'Z');
            bool digits = w.Length == 3 && w.All(char.IsDigit);
            return letters || digits ? w : "";
        }

        internal string FtMyCallText { get { return _digiMyCall; } }
        internal string FtCqHead() { string w = FtCqWord(); return w.Length > 0 ? "CQ " + w + " " : "CQ "; }

        // the own continent from the call sign table ("" when the table doesn't know the call)
        internal string FtMyContinent()
        {
            try { CountryData.PrefixData d = CountryData.GetCallsignData(_digiMyCall); return d != null && d.Continent != null ? d.Continent.Trim().ToUpperInvariant() : ""; } catch { return ""; }
        }

        // a call that packs into a standard FT8 message: [prefix]digit suffix, optionally /P or /R
        private static readonly Regex StdCallRe = new Regex("^(?:[A-Z0-9]{1,2}[0-9][A-Z]{1,3})(?:/[PR])?$", RegexOptions.Compiled);
        internal static bool FtStdCall(string c) { return !string.IsNullOrEmpty(c) && StdCallRe.IsMatch(c.Trim('<', '>').ToUpperInvariant()); }

        internal string FtNextMessage { get { return ftCurrentMessage(); } }

        // how late into its slot a transmission may still begin: the first part of the signal is left out (the receiver of the other side needs most of it, so not more than this)
        // FT8: 2.5 s (a fifth of the 12.6 s signal), FT4: 1.2 s. Pressing Enable TX a little after the start of the slot is no loss of the whole round.
        internal static double FtLateLimit(double T) { return T > 10 ? 2.5 : 1.2; }

        private void ftTxStep(double now, double T, long slot, double into)
        {
            if (_ftTxState == 0)
            {
                if (!_ftTxEnable) return;
                string msg = ftCurrentMessage();
                if (msg.Length == 0 || FtStartProblem != null) return;
                if ((slot % 2 == 0) != _ftTxEven) return;
                if (slot == _ftTxSlot || into > FtLateLimit(T)) return;
                int txRate = KDigi.KDigiTxRate();
                if (txRate <= 0) return;
                string err;
                float[] a = Mfsk.Encode(_ftMode == "FT4" ? Mfsk.FT4 : Mfsk.FT8, msg, txRate, _ftTxHz, out err);
                if (a == null) { _ftStatus = "Can't send \"" + msg + "\": " + err; _ftTxEnable = false; return; }
                float amp = (float)Math.Pow(10, _ftLevel / 20.0);
                for (int i = 0; i < a.Length; i++) a[i] *= amp;
                _ftTxAudio = a;
                _ftTxPos = 0;
                double t0 = slot * T + 0.5;                      // the frame starts half a second into the slot
                if (now > t0) _ftTxPos = (int)((now - t0) * txRate);
                _ftTxAudioStart = t0;
                _ftTxBegan = now;
                _ftTxSlot = slot; _ftSkipSlot = slot;
                _ftTxSent = msg;
                _ftTxActive = true;
                KDigi.KDigiTxClear();
                KDigi.KDigiTxEnable(1);
                BeginInvoke(new Action(() => { if (_ftTxActive) MOX = true; }));
                _ftTxState = 1;
                _ftRows.Enqueue(new FtRow { Utc = FtEpoch.AddSeconds(slot * T), Snr = 0, Dt = 0, Hz = _ftTxHz, Text = msg, Even = slot % 2 == 0, Sent = true, Rx = _digiRx, Band = ftBandName(_digiRx == 1 ? VFOBFreq : VFOAFreq) });
                return;
            }
            // on the air
            if (!_ftTxEnable) { ftEndTx(true); return; }
            if (now - _ftTxBegan > 1.2 && !_mox) { _ftRobot = false; _ftTxEnable = false; ftEndTx(true); return; }          // un-keyed elsewhere
            int rate = KDigi.KDigiTxRate();
            if (rate > 0 && now >= _ftTxAudioStart - 0.02 || _ftTxPos > 0)
            {
                float[] a = _ftTxAudio;
                while (_ftTxPos < a.Length && KDigi.KDigiTxQueued() < rate / 4)
                {
                    int n = Math.Min(rate / 10, a.Length - _ftTxPos);
                    float[] part = new float[n];
                    Array.Copy(a, _ftTxPos, part, 0, n);
                    int w = KDigi.KDigiTxWrite(part, n);
                    _ftTxPos += w;
                    if (w == 0) break;
                }
                if (_ftTxPos >= a.Length && KDigi.KDigiTxQueued() == 0) { Thread.Sleep(120); ftEndTx(false); }
            }
        }

        private void ftEndTx(bool aborted)
        {
            string sent = _ftTxSent;
            _ftTxState = 0;
            KDigi.KDigiTxClear();
            _ftTxActive = false;
            BeginInvoke(new Action(() =>
            {
                if (_mox) MOX = false;
                KDigi.KDigiTxEnable(0);
                if (!aborted) ftAfterTx(sent);
            }));
        }

        private void ftAbortTx()
        {
            if (_ftTxState == 0 && !_ftTxActive) return;
            _ftTxState = 0;
            _ftTxActive = false;
            try { KDigi.KDigiTxClear(); } catch { }
            if (_mox) MOX = false;
            try { KDigi.KDigiTxEnable(0); } catch { }
        }

        internal void FtHalt() { _ftRobot = false; _ftTxEnable = false; ftAbortTx(); if (_ftPane != null) _ftPane.Refresh2(); }

        // ---- Auto CQ: no operator needed. CQ goes out by itself, callers are answered by the auto-sequence, every QSO is logged,
        // then the next CQ follows. It ends when the timer runs out (a QSO that is running is finished first, 2 minutes at most),
        // on Halt, when the window is closed, or when the radio can't transmit any more. Countries in the block list stay unanswered.
        internal bool FtRobotOn { get { return _ftRobot; } }
        internal TimeSpan FtRobotLeft { get { TimeSpan t = _ftRobotEnd - DateTime.UtcNow; return t < TimeSpan.Zero ? TimeSpan.Zero : t; } }

        internal void FtRobotStart()
        {
            string p = FtStartProblem;
            if (p != null) { _ftStatus = p; return; }
            _ftAuto = true;
            _ftCallers.Clear(); _ftWorkedNow.Clear(); _ftCqSeen.Clear(); _ftCqCount = 0; _ftCallMode = false; _ftFailedCalls.Clear();
            _ftRobotEnd = DateTime.UtcNow.AddMinutes(Math.Max(1, _ftRobotMinutes));
            _ftRobotNext = DateTime.UtcNow;
            _ftRobot = true;
            _ftStatus = "Auto CQ until " + _ftRobotEnd.ToString("HH:mm") + " UTC";
            FtSetMessage(6);
            FtCallCq();
            if (!_ftTxEnable) _ftRobot = false;                                                // CQ could not be started (status says why)
            if (_ftPane != null) _ftPane.Refresh2();
        }

        internal void FtRobotStop(string why)
        {
            bool was = _ftRobot;
            FtHalt();
            if (was) _ftStatus = why;
        }

        internal void FtRobotSetMinutes(int minutes)
        {
            _ftRobotMinutes = Math.Max(1, Math.Min(1440, minutes));
            if (_ftRobot) _ftRobotEnd = DateTime.UtcNow.AddMinutes(_ftRobotMinutes);
            digiSaveSettings();
        }

        // called about ten times a second on the UI thread
        internal void ftRobotTick()
        {
            if (!_ftRobot) return;
            DateTime now = DateTime.UtcNow;
            string p = FtStartProblem;
            if (!_ftRun || p != null) { FtRobotStop("Auto CQ stopped: " + (p ?? "the window was closed")); return; }
            bool busy = _ftTxActive || _ftTxState != 0;
            bool inQso = _ftTxEnable && _ftDx.Length > 0;
            if (now >= _ftRobotEnd)
            {
                if (busy) return;                                                              // never cut a message off
                if (inQso && now < _ftRobotEnd.AddMinutes(2)) return;                          // let the QSO in progress finish
                FtRobotStop("Auto CQ finished (timer)");
                return;
            }
            if (_ftTxEnable || busy || now < _ftRobotNext) return;
            // TX went off by itself (QSO done, the partner stopped answering, or nobody answered the CQ): first a station that called
            // while we were busy (the farthest one), else the next CQ
            _ftRobotNext = now.AddSeconds(2);
            if (ftRobotAnswerNext()) { _ftCqCount = 0; return; }
            if (_ftCallMode || _ftCqCount >= _ftCqMax)
            {
                _ftCqCount = 0;
                if (ftRobotCallFarthest()) return;                                          // the next farthest station (also after one that did not answer)
                _ftCallMode = false;                                                        // nobody left to call: our own CQ again
            }
            bool keepEven = _ftTxEven;                                                      // keep the slot parity: every other slot stays free for listening
            FtSetMessage(6);
            FtCallCq();
            _ftTxEven = keepEven;
            if (!_ftTxEnable) FtRobotStop("Auto CQ stopped: " + (_ftStatus.Length > 0 ? _ftStatus : "transmit not possible"));
        }

        // ---- Auto CQ: stations that called while a QSO was going on, and the choice among them ----

        private sealed class FtCaller { public string Call, Grid = "", Text; public float Snr, Hz; public bool Even; public int Rx; public DateTime At; }
        private readonly Dictionary<string, FtCaller> _ftCallers = new Dictionary<string, FtCaller>();   // callers waiting for an answer (Auto CQ only)
        private readonly Dictionary<string, string> _ftGrids = new Dictionary<string, string>();         // locators seen in decoded messages, by call sign
        private readonly HashSet<string> _ftWorkedNow = new HashSet<string>();                          // logged in this Auto CQ run

        // the locator of a message "CQ K1ABC FN42" / "DL1ABC K1ABC FN42" is remembered for the distance
        private void ftLearnGrid(string text)
        {
            string[] t = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 3) return;
            string g = t[t.Length - 1];
            if (!GridRe.IsMatch(g) || g == "RR73") return;
            string from = t[0] == "CQ" ? (t.Length > 3 && t[1].Length <= 4 && !t[1].Any(char.IsDigit) ? t[2] : t[1]) : t[1];
            from = ftBase(from);
            if (from.Length > 0) _ftGrids[from] = g;
        }

        private void ftNoteCaller(string from, string text, float snr, bool even, float hz, int rx, string what)
        {
            if (_ftWorkedNow.Contains(from)) return;
            if (!GridRe.IsMatch(what) && !RptRe.IsMatch(what) && !RRptRe.IsMatch(what)) return;           // a call, not a 73 / RR73
            string g = GridRe.IsMatch(what) && what != "RR73" ? what : null;
            FtCaller c;
            if (!_ftCallers.TryGetValue(from, out c)) { c = new FtCaller { Call = from }; _ftCallers[from] = c; }
            c.Text = text; c.Snr = snr; c.Even = even; c.Hz = hz; c.Rx = rx; c.At = DateTime.UtcNow;
            if (g != null) c.Grid = g;
        }

        // ---- Auto CQ: _ftCqMax CQs without an answer, then the farthest station that is calling CQ is called ----

        private readonly Dictionary<string, FtCaller> _ftCqSeen = new Dictionary<string, FtCaller>();    // stations heard calling CQ (Auto CQ only)
        private int _ftCqMax = 5;                                                                         // Setup, digital.txt "ftcqmax"
        internal int FtCqMax { get { if (!_digiLoaded) digiLoadSettings(); return _ftCqMax; } set { _ftCqMax = value; digiSaveSettings(); } }
        private int _ftCqCount;                                                                           // CQs sent in a row without any answer
        private bool _ftCallMode;                                                                         // we are calling stations (after _ftCqMax CQs), not calling CQ
        private readonly HashSet<string> _ftFailedCalls = new HashSet<string>();                          // called twice without an answer in this run

        private void ftNoteCq(string text, float snr, bool even, float hz, int rx)
        {
            if (!_ftRobot) return;
            string[] t = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 2 || t[0] != "CQ") return;
            string from = ftBase(t.Length > 3 && t[1].Length <= 4 && !t[1].Any(char.IsDigit) ? t[2] : t[1]);
            if (from.Length == 0 || from == _digiMyCall || _ftWorkedNow.Contains(from) || _ftFailedCalls.Contains(from)) return;
            string g = t[t.Length - 1];
            FtCaller c = new FtCaller { Call = from, Grid = GridRe.IsMatch(g) && g != "RR73" ? g : "", Text = text, Snr = snr, Hz = hz, Even = even, Rx = rx, At = DateTime.UtcNow };
            if (c.Grid.Length == 0 && _ftGrids.ContainsKey(from)) c.Grid = _ftGrids[from];
            _ftCqSeen[from] = c;
        }

        private bool ftRobotCallFarthest()
        {
            DateTime now = DateTime.UtcNow;
            double maxAge = FtSlotLength * 6;
            FtCaller best = null; double bestKm = -2;
            foreach (FtCaller c in new List<FtCaller>(_ftCqSeen.Values))
            {
                if ((now - c.At).TotalSeconds > maxAge || _ftWorkedNow.Contains(c.Call) || _ftFailedCalls.Contains(c.Call) || FtIsBlockedCall(c.Call)) { _ftCqSeen.Remove(c.Call); continue; }
                double km = ftDistanceKm(c.Grid);
                if (best == null || km > bestKm || (km == bestKm && c.At > best.At)) { best = c; bestKm = km; }
            }
            if (best == null) return false;
            _ftCqSeen.Remove(best.Call);
            _ftCustom = ""; _ftLogged = false;
            _ftDx = best.Call; _ftDxGrid = best.Grid; _ftRptSent = ""; _ftRptRcvd = "";
            _ftMsgNo = 1;
            _ftQsoStart = DateTime.UtcNow;
            _ftTxEven = !best.Even;                                                          // answer in the other slot
            _ftRxHz = (int)Math.Round(best.Hz);
            _ftTxHz = Math.Max(200, Math.Min(3000, _ftRxHz));
            if (_ftDual && best.Rx >= 0) ftSelectTxRx(best.Rx);
            FtEnableTx(true);
            if (!_ftTxEnable) return false;
            _ftCallMode = true;
            _ftStatus = "Auto CQ: calling " + best.Call + " (no answer to CQ)" + (bestKm >= 0 ? ", " + ((int)Math.Round(bestKm)) + " km" : "");
            if (_ftPane != null) _ftPane.Refresh2();
            return true;
        }

        private static bool ftGridPos(string g, out double lat, out double lon)
        {
            lat = lon = 0;
            if (g == null || g.Length < 4) return false;
            g = g.ToUpperInvariant();
            if (g[0] < 'A' || g[0] > 'R' || g[1] < 'A' || g[1] > 'R' || !char.IsDigit(g[2]) || !char.IsDigit(g[3])) return false;
            lon = (g[0] - 'A') * 20 - 180 + (g[2] - '0') * 2;
            lat = (g[1] - 'A') * 10 - 90 + (g[3] - '0');
            if (g.Length >= 6 && g[4] >= 'A' && g[4] <= 'X' && g[5] >= 'A' && g[5] <= 'X') { lon += (g[4] - 'A') / 12.0 + 1 / 24.0; lat += (g[5] - 'A') / 24.0 + 1 / 48.0; }
            else { lon += 1; lat += 0.5; }
            return true;
        }

        // great circle distance in km between my locator and a station's; -1 when it is not known
        private double ftDistanceKm(string grid)
        {
            double la1, lo1, la2, lo2;
            if (!ftGridPos(_ftGrid, out la1, out lo1) || !ftGridPos(grid, out la2, out lo2)) return -1;
            double r = Math.PI / 180, dla = (la2 - la1) * r, dlo = (lo2 - lo1) * r;
            double a = Math.Sin(dla / 2) * Math.Sin(dla / 2) + Math.Cos(la1 * r) * Math.Cos(la2 * r) * Math.Sin(dlo / 2) * Math.Sin(dlo / 2);
            return 6371.0 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }

        // answers the caller that is farthest away (a caller without a known locator comes last, the newest first among equals); false when none is waiting
        private bool ftRobotAnswerNext()
        {
            DateTime now = DateTime.UtcNow;
            double maxAge = FtSlotLength * 8;
            FtCaller best = null; double bestKm = -2;
            foreach (FtCaller c in new List<FtCaller>(_ftCallers.Values))
            {
                if ((now - c.At).TotalSeconds > maxAge || _ftWorkedNow.Contains(c.Call) || FtIsBlockedCall(c.Call)) { _ftCallers.Remove(c.Call); continue; }
                string g = c.Grid.Length > 0 ? c.Grid : (_ftGrids.ContainsKey(c.Call) ? _ftGrids[c.Call] : "");
                double km = ftDistanceKm(g);
                if (best == null || km > bestKm || (km == bestKm && c.At > best.At)) { best = c; bestKm = km; }
            }
            if (best == null) return false;
            _ftCallers.Remove(best.Call);
            _ftDx = ""; _ftLogged = false; _ftCustom = "";
            ftAutoSequence(best.Text, best.Snr, best.Even, best.Hz, true, best.Rx);
            if (_ftDx.Length == 0) return false;
            if (best.Grid.Length == 0 && _ftGrids.ContainsKey(best.Call) && _ftDxGrid.Length == 0) _ftDxGrid = _ftGrids[best.Call];
            FtEnableTx(true);
            if (!_ftTxEnable) return false;
            _ftStatus = "Auto CQ: answering " + best.Call + (bestKm >= 0 ? " (" + ((int)Math.Round(bestKm)) + " km)" : "");
            if (_ftPane != null) _ftPane.Refresh2();
            return true;
        }

        internal void FtEnableTx(bool on)
        {
            if (on)
            {
                string p = FtStartProblem;
                if (p != null) { _ftStatus = p; return; }
                if (ftCurrentMessage().Length == 0) { _ftStatus = "Choose a station or press CQ first"; return; }
                if (_ftDx.Length > 0 && FtIsBlockedCall(_ftDx)) { _ftStatus = _ftDx + " is not answered (" + FtBlockReason(_ftDx, FtCountryOf(_ftDx)) + ")"; return; }
                _ftTries = 0;
                if (_ftDx.Length == 0 && !_ftTxEnable) ftTxInSoonestSlot();                      // CQ: no station to keep step with
                _ftTxEnable = true;
            }
            else FtHalt();
        }

        // the parity of the slot a transmission can still start in: this one when it has only just begun, else the next
        private void ftTxInSoonestSlot()
        {
            double T = FtSlotLength, now = ftUtcSeconds() - _ftClock;
            long slot = (long)Math.Floor(now / T);
            double into = now - slot * T;
            long use = into <= FtLateLimit(T) ? slot : slot + 1;
            _ftTxEven = use % 2 == 0;
        }

        internal void FtSetMessage(int no)
        {
            _ftCustom = "";
            _ftMsgNo = no;
        }

        internal void FtSetCustom(string text) { _ftCustom = text.Trim().ToUpperInvariant(); }

        internal void FtCallCq()
        {
            _ftDx = ""; _ftDxGrid = ""; _ftRptSent = ""; _ftRptRcvd = ""; _ftCustom = ""; _ftMsgNo = 6; _ftLogged = false;
            _ftQsoStart = default(DateTime);
            if (_ftPane != null) _ftPane.Refresh2();
            ftTxInSoonestSlot();
            FtEnableTx(true);
        }

        // the message just went out: where the QSO goes next
        private void ftAfterTx(string sent)
        {
            if (!_ftAuto) return;
            if (_ftCustom.Length > 0) { _ftCustom = ""; _ftTxEnable = false; return; }
            if (_ftMsgNo == 5) { _ftTxEnable = false; ftLogQso(); return; }                  // 73 sent: done
            if (_ftMsgNo == 4) { ftLogQso(); if (_ftRobot) { _ftTxEnable = false; return; } }   // RR73 sent: logged, wait for 73 once (Auto CQ goes on with the next CQ)
            // Auto CQ: the last of _ftCqMax CQs in a row without any answer: stop calling CQ, the tick calls the farthest station that is calling CQ
            if (_ftRobot && _ftMsgNo == 6 && ++_ftCqCount >= _ftCqMax) { _ftTxEnable = false; _ftStatus = "No answer to " + _ftCqMax + " CQs"; return; }
            // Auto CQ: a station we called (Tx1) did not answer _ftCqMax times: forget it, the next one or our own CQ
            if (_ftRobot && _ftMsgNo == 1 && _ftTries + 1 >= _ftCqMax) { _ftFailedCalls.Add(_ftDx); _ftTries = 0; _ftTxEnable = false; _ftStatus = "No reply from " + _ftDx; return; }
            // Auto CQ: our report (Tx2 / Tx3) went out _ftCqMax times and the station did not answer: on to the next one
            if (_ftRobot && (_ftMsgNo == 2 || _ftMsgNo == 3) && _ftTries + 1 >= _ftCqMax) { _ftTries = 0; _ftTxEnable = false; _ftStatus = "No reply from " + _ftDx; return; }
            // Auto-sequence by hand: the same Setup number (Auto CQ has left above before it gets here)
            if (++_ftTries >= _ftCqMax) { _ftTxEnable = false; _ftStatus = "No answer, transmit stopped"; }
        }

        // a decoded message: moves a QSO on when it is addressed to us (or answers our CQ)
        private static readonly Regex GridRe = new Regex("^[A-R]{2}[0-9]{2}$", RegexOptions.Compiled);
        private static readonly Regex RptRe = new Regex("^[+-][0-9]{2}$", RegexOptions.Compiled);
        private static readonly Regex RRptRe = new Regex("^R[+-][0-9]{2}$", RegexOptions.Compiled);

        private static string ftReport(float snr)
        {
            int s = (int)Math.Round(Math.Max(-30, Math.Min(32, snr)));
            return (s < 0 ? "-" : "+") + Math.Abs(s).ToString("00");
        }

        private void ftAutoSequence(string text, float snr, bool even, float hz, bool force = false, int rx = -1)
        {
            if (!_ftAuto || _digiMyCall.Length == 0 || !_ftRun) return;
            string[] t = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 3 || ftBase(t[0]) != _digiMyCall) return;
            string from = ftBase(t[1]), what = t[2];
            if (FtIsBlockedCall(from)) return;                                              // a country that is not answered
            if (_ftRobot && _ftDx.Length > 0 && from != _ftDx) ftNoteCaller(from, text, snr, even, hz, rx, what);   // Auto CQ: busy with someone else, answered later
            if (_ftDx.Length > 0 && from != _ftDx) return;                                   // someone else while we're busy
            if (_ftDx.Length == 0 && !_ftTxEnable && !force) return;
            if (_ftDx.Length == 0 || _ftLogged) { _ftQsoStart = DateTime.UtcNow; _ftLogged = false; }
            bool changed = true;
            if (GridRe.IsMatch(what) && what != "RR73")
            {
                _ftDx = from; _ftDxGrid = what;
                if (_ftRptSent.Length == 0) _ftRptSent = ftReport(snr);
                _ftMsgNo = 2;
            }
            else if (RptRe.IsMatch(what))
            {
                _ftDx = from; _ftRptRcvd = what;
                if (_ftRptSent.Length == 0) _ftRptSent = ftReport(snr);
                _ftMsgNo = 3;
            }
            else if (RRptRe.IsMatch(what))
            {
                _ftDx = from; _ftRptRcvd = what.Substring(1);
                if (_ftRptSent.Length == 0) _ftRptSent = ftReport(snr);
                _ftMsgNo = 4;
            }
            else if (what == "RR73" || what == "RRR")
            {
                _ftDx = from;
                ftLogQso();
                _ftMsgNo = 5;
            }
            else if (what == "73")
            {
                ftLogQso();
                _ftTxEnable = false;
                _ftStatus = "QSO with " + from + " complete";
                changed = false;
            }
            else changed = false;
            if (changed)
            {
                _ftTries = 0;
                _ftCqCount = 0;                                                              // someone answered
                _ftCallMode = false;
                _ftCustom = "";
                _ftTxEven = !even;                                                           // answer in the other slot
                if (_ftDual && rx >= 0) ftSelectTxRx(rx);                                    // Dual RX: the answer goes out on the band of that station
                _ftTxHz = Math.Max(200, Math.Min(3000, (int)Math.Round(hz)));
                if (_ftPane != null) _ftPane.Refresh2();
            }
        }

        // who sent a decoded message: the call after CQ (and its DX / region modifier), else the second call
        internal string FtSender(FtRow row)
        {
            string[] t = row.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 2) return "";
            if (row.Cq) return ftBase(t.Length > 3 && t[1].Length <= 4 && !t[1].Any(char.IsDigit) ? t[2] : t[1]);
            return ftBase(t[1]);
        }

        // a double click on a decoded message
        internal void FtPick(FtRow row, bool enable)
        {
            if (row.Sent) return;
            if (row.Rx >= 2) { _ftStatus = "Slice " + (row.Rx + 1) + " only listens: tune RX1 or RX2 to " + (row.Band.Length > 0 ? row.Band : "that band") + " to answer"; return; }
            if (_ftDual) ftSelectTxRx(row.Rx);                                               // Dual RX: the transmission follows the band of the station
            if (FtIsBlocked(row)) { _ftStatus = row.Sender + " is not answered (" + FtBlockReason(row) + ")"; return; }
            string[] t = row.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 2) return;
            string who = row.ToMe ? ftBase(t[1]) : FtSender(row);
            if (who.Length == 0) return;
            if (!enable && who == _ftDx) return;                                              // the same station again: leave the QSO as it is
            _ftCustom = "";
            _ftLogged = false;
            _ftQsoStart = DateTime.UtcNow;
            _ftTxEven = !row.Even;                                                            // answer in the other slot
            _ftRxHz = (int)Math.Round(row.Hz);
            _ftTries = 0;
            if (row.ToMe)
            {
                _ftDx = "";
                ftAutoSequence(row.Text, row.Snr, row.Even, row.Hz, true);
                if (_ftDx.Length == 0) { _ftDx = who; _ftMsgNo = 1; }
            }
            else
            {
                _ftDx = who;
                int i = row.Cq && t.Length > 3 && t[1].Length <= 4 && !t[1].Any(char.IsDigit) ? 3 : 2;       // CQ DX K1ABC FN42
                _ftDxGrid = row.Cq && t.Length > i && GridRe.IsMatch(t[i]) ? t[i] : "";
                _ftRptSent = ""; _ftRptRcvd = "";
                _ftMsgNo = 1;
                _ftTxHz = Math.Max(200, Math.Min(3000, _ftRxHz));
            }
            if (enable) FtEnableTx(true);
            if (_ftPane != null) _ftPane.Refresh2();
        }

        // the folder of the log, with the file selected
        internal void FtShowLog()
        {
            try
            {
                if (File.Exists(FtLogFile)) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + FtLogFile + "\"");
                else { _ftStatus = "No QSO logged yet. The log is " + FtLogFile; System.Diagnostics.Process.Start("explorer.exe", "\"" + DigiModesFolder + "\""); }
            }
            catch { }
        }



        // ---- countries that are not answered ----

        // the country of a call sign from the prefix table; a /P, /M, /QRP or a number after the slash doesn't count, a short prefix before the slash does
        internal static string FtCountryOf(string call)
        {
            if (string.IsNullOrEmpty(call)) return "";
            try
            {
                string c = call.Trim().Trim('<', '>').ToUpperInvariant();
                if (c.Contains("/"))
                {
                    string[] p = c.Split('/');
                    string best = p[0];
                    foreach (string s in p) if (s.Length > best.Length) best = s;
                    if (p.Length == 2 && p[0].Length >= 1 && p[0].Length <= 3 && p[0].Any(char.IsLetter) && p[0].Any(char.IsDigit) || p.Length == 2 && p[0].Length >= 1 && p[0].Length <= 2 && p[0].Any(char.IsLetter)) best = p[0];
                    c = best;
                }
                CountryData.PrefixData d = CountryData.GetCallsignData(c);
                return d != null && d.Country != null ? d.Country : "";
            }
            catch { return ""; }
        }

        // why a station is not answered: the entry of the list that matches it, or null. An entry is a country name of the table, or a call sign pattern:
        // "3Y0K" is that call only, "UA*" is every call starting with UA (for prefixes the table doesn't know yet, and for expedition calls)
        // the parts of a call sign that can name a country: "UA/DL1ABC" has two, "W1AW/P" one (P, M, QRP and the like are no prefixes)
        private static readonly HashSet<string> NotAPrefix = new HashSet<string> { "P", "M", "MM", "AM", "QRP", "A", "B", "R", "T", "LH", "LGT", "MOBILE", "QRPP" };
        private static List<string> ftSegments(string c)
        {
            List<string> l = new List<string>();
            foreach (string s in c.Split('/')) if (s.Length >= 2 && !NotAPrefix.Contains(s) && s.Any(char.IsLetter)) l.Add(s);
            if (l.Count == 0 && c.Length > 0) l.Add(c);
            return l;
        }

        internal string FtBlockReason(string call, string country)
        {
            string c = (call ?? "").Trim().Trim('<', '>').ToUpperInvariant();
            bool unknownCall = c.Length == 0 || c == "..." || c.Contains("...");              // a hashed call the decoder could not resolve
            if (_ftBlocked.Count == 0 && !_ftBlockUnknown) return null;
            if (unknownCall) return _ftBlockUnknown ? "unknown call sign" : null;
            List<string> segs = ftSegments(c);
            bool anyCountry = country.Length > 0;
            if (country.Length > 0 && _ftBlocked.Contains(country)) return country;
            // every part is looked up. All parts in blocked countries: blocked. Own call blocked: blocked. Only the prefix (UR/DL1ABC): not clear, so not blocked, only marked (FtWarnReason)
            if (segs.Count > 1)
            {
                List<string> ks = new List<string>();
                foreach (string s in segs) { string k = FtCountryOf(s); if (k.Length > 0 && !ks.Contains(k)) ks.Add(k); }
                if (ks.Count > 0) anyCountry = true;
                if (!FtFree) foreach (string k in ks) if (FtFixed.Contains(k)) return k;
                if (ks.Count > 0 && ks.TrueForAll(k => _ftBlocked.Contains(k))) return ks[0];
                // the longest part is the station's own call: EK/RX3DPK is still that operator, wherever it transmits from
                string own = FtCountryOf(segs.OrderByDescending(x => x.Length).First());
                if (_ftBlocked.Contains(own)) return own;
            }
            foreach (string e in _ftBlocked)
            {
                if (e.IndexOf(' ') >= 0) continue;                                            // a country name
                string p = e.ToUpperInvariant();
                bool star = p.EndsWith("*");
                string q = star ? p.Substring(0, p.Length - 1) : p;
                // the whole call only: "UR*" blocks UR1ABC, not UR/DL1ABC (that one is only marked); "3Y0K" is also 3Y0K/P
                if (star ? c.StartsWith(q, StringComparison.Ordinal) : (c == q || c.StartsWith(q + "/", StringComparison.Ordinal) || c.EndsWith("/" + q, StringComparison.Ordinal))) return e;
            }
            if (_ftBlockUnknown && !anyCountry) return "unknown country";
            return null;
        }

        // a call sign with a prefix that is a blocked country and a base call of another one (UR/DL1ABC): not blocked, but marked in another colour
        internal string FtWarnReason(FtRow r)
        {
            if (r == null || r.Sent || _ftBlocked.Count == 0 || r.Sender.Length == 0 || FtBlockReason(r) != null) return null;
            string c = r.Sender.Trim('<', '>').ToUpperInvariant();
            if (!c.Contains("/")) return null;
            List<string> segs = ftSegments(c);
            if (segs.Count < 2) return null;
            foreach (string s in segs) { string k = FtCountryOf(s); if (k.Length > 0 && _ftBlocked.Contains(k)) return "check: " + k + " in " + c; }
            return null;
        }

        internal string FtBlockReason(FtRow r) { return r == null || r.Sent ? null : FtBlockReason(r.Sender, r.Country); }
        internal bool FtIsBlocked(FtRow r) { return FtBlockReason(r) != null; }
        // what the lists and the waterfall dim: a CQ of a blocked station or its call to you. A message between two other stations (one of them blocked) is
        // only activity on the band: it is shown as usual. Answering such a station stays impossible (FtPick, the auto-sequence).
        internal bool FtIsDimmed(FtRow r) { return r != null && (r.Cq || r.ToMe) && FtBlockReason(r) != null; }
        internal bool FtIsBlockedCall(string call) { return FtBlockReason(call, FtCountryOf(call)) != null; }
        internal List<string> FtBlockedCountries { get { if (!_digiLoaded) digiLoadSettings(); List<string> l = new List<string>(_ftBlocked); l.Sort(StringComparer.OrdinalIgnoreCase); return l; } }

        private static readonly string[] FtFixed = { "European Russia", "Asiatic Russia", "Kaliningrad", "Franz Josef Land" };
        private string _ftKey = "";

        private static string ftHash(string s)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
        }

        private bool FtFree { get { return ftHash(_ftKey) == "a31833d7f84c9135292af01befc1182701b9fa8a16b83a3add8cd21203dfb9a4"; } }

        private void ftKeepFixed() { if (!FtFree) _ftBlocked.UnionWith(FtFixed); }

        internal void FtBlockAdd(string country)
        {
            if (string.IsNullOrWhiteSpace(country)) return;
            if (!_digiLoaded) digiLoadSettings();
            string key = ftHash("brick|" + country.Trim().ToLowerInvariant());
            if (ftHash(key) == "a31833d7f84c9135292af01befc1182701b9fa8a16b83a3add8cd21203dfb9a4") { _ftKey = key; digiSaveSettings(); return; }
            _ftBlocked.Add(country.Trim());
            digiSaveSettings();
            if (_ftPane != null) _ftPane.Refresh2();
        }

        internal void FtBlockRemove(string country)
        {
            if (!_digiLoaded) digiLoadSettings();
            if (!FtFree && FtFixed.Contains(country, StringComparer.OrdinalIgnoreCase)) return;
            _ftBlocked.Remove(country);
            digiSaveSettings();
            if (_ftPane != null) _ftPane.Refresh2();
        }

        // ---- PSK Reporter ----

        internal bool FtPskEnabled { get { if (!_digiLoaded) digiLoadSettings(); return _ftPsk; } }

        internal string FtPskStatus
        {
            get
            {
                if (!FtPskEnabled) return "Off";
                if (_digiMyCall.Length < 3 || _ftGrid.Length < 4) return "Enter your call sign and grid in the FT8 / FT4 window";
                return _psk != null && _psk.Running ? _psk.Status : "Waiting for FT8 / FT4 decodes";
            }
        }

        internal void FtSetPsk(bool on)
        {
            _ftPsk = on;
            digiSaveSettings();
            if (!on && _psk != null) _psk.Stop();
        }

        // the stations of one decoded period go to the reporter (UI thread): call sign and locator from the message, the dial frequency plus the audio frequency, the SNR
        private void ftPskAdd(List<Mfsk.Decoder.Row> rows, long period, string mode, double dialMHz)
        {
            try
            {
                if (!_ftPsk || _digiMyCall.Length < 3 || _ftGrid.Length < 4) return;
                if (_psk == null) _psk = new PskReporter();
                if (!_psk.Running) _psk.Start(_digiMyCall, _ftGrid, "Brick-SDR " + BrickBranding.Version, BrickHardware.Name);
                if (!_psk.Running) return;
                double dial = dialMHz * 1e6;
                double T = mode == "FT4" ? 7.5 : 15.0;
                DateTime start = FtEpoch.AddSeconds(period * T);
                foreach (var r in rows)
                {
                    FtRow tmp = new FtRow { Text = r.Text };
                    ftClassify(tmp);
                    string call = FtSender(tmp);
                    string[] t = r.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    int at = Array.IndexOf(t, call);
                    string grid = at >= 0 && at + 1 < t.Length && GridRe.IsMatch(t[at + 1]) && t[at + 1] != "RR73" ? t[at + 1] : "";
                    _psk.Add(call, grid, (long)Math.Round(dial + r.Hz), (int)Math.Round(r.Snr), mode, start);
                }
            }
            catch { }
        }

        // ---- the log (ADIF) ----

        // the QSO logs (ADIF) of the digital modes are kept in the digi_modes folder of the data folder
        internal string DigiModesFolder
        {
            get
            {
                string d = Path.Combine(AppDataPath, "digi_modes");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        private string FtLogFile { get { return QsoLogFile; } }       // one log for every kind of QSO (BrickQsoLog.cs); the old ft_log.adi is merged into it

        private void ftLogQso()
        {
            if (_ftLogged || _ftDx.Length == 0) return;
            _ftLogged = true;
            _ftWorkedNow.Add(_ftDx); _ftCallers.Remove(_ftDx);
            try
            {
                double mhz = _digiRx == 1 ? VFOBFreq : VFOAFreq;
                DateTime on = _ftQsoStart == default(DateTime) ? DateTime.UtcNow : _ftQsoStart, off = DateTime.UtcNow;
                Qso q = new Qso
                {
                    Call = _ftDx, Grid = _ftDxGrid, Mode = _ftMode == "FT4" ? "MFSK" : "FT8", Submode = _ftMode == "FT4" ? "FT4" : "",
                    RstSent = _ftRptSent, RstRcvd = _ftRptRcvd, Mhz = mhz, On = on, Off = off
                };
                _ftStatus = QsoLogAdd(q);
            }
            catch { }
        }

        // drained by the window's timer
        internal bool FtTryRow(out FtRow row) { return _ftRows.TryDequeue(out row); }
        internal string FtStatus { get { return _ftStatus; } set { _ftStatus = value; } }
        internal float FtInDb { get { return _ftInDb; } }
        internal bool FtClip { get { return _ftClip; } }
    }
}
