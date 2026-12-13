/*  BrickDigiSetup.cs

    Setup - General - DIGI MODES (after Navigation): a tab for the digital modes with a page each for FT8 / FT4, RTTY and FreeDV.
    The FT8 / FT4 page has the Network Services group with PSK Reporter spotting (BrickPskReporter.cs).
    Built at run time like the other Brick additions to Setup; the choices are kept in digital.txt, not in the Setup database.
*/

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace BrickSDR
{
    public partial class Setup
    {
        private TabPage tpBrickDigi;
        private CheckBox brickChkPsk;
        private Label brickPskStatus;
        private Timer brickDigiTimer;

        // Online logs: the QSOs of every mode go to QRZ.com, eQSL, Club Log and LoTW (BrickOnlineLogs.cs)
        private void BrickBuildOnlineLogsPage(TabControl tc)
        {
            console.OnlineLogsInit();
            OnlineLogsConfig c = OnlineLogs.Config;
            TabPage pg = new TabPage("Online logs") { BackColor = SystemColors.Control, AutoScroll = true };
            tc.TabPages.Add(pg);
            Func<string, int, int, int, GroupBox> grp = (t, y, h, x) => { GroupBox g = new GroupBox { Text = t, Location = new Point(10, y), Size = new Size(680, h) }; pg.Controls.Add(g); return g; };
            Func<GroupBox, string, int, int, int, string, bool, TextBox> field = (g, cap, x, y, w, val, pass) =>
            {
                g.Controls.Add(new Label { Text = cap, AutoSize = true, Location = new Point(x, y + 3) });
                TextBox t = new TextBox { Location = new Point(x + 90, y), Width = w, Text = val, UseSystemPasswordChar = pass };
                g.Controls.Add(t); return t;
            };
            Label hint = new Label { AutoSize = false, Location = new Point(12, 6), Size = new Size(660, 44), ForeColor = SystemColors.GrayText,
                Text = "Every QSO logged in any mode (FT8 / FT4 automatically, the others with Log QSO in the DIGI menu or the RTTY / CW window) is sent to the services switched on here. Keys and passwords are stored encrypted for this Windows user." };
            pg.Controls.Add(hint);

            GroupBox gq = grp("QRZ.com Logbook", 54, 100, 0);
            CheckBox cq = new CheckBox { Text = "Upload", AutoSize = true, Location = new Point(16, 24), Checked = c.Qrz };
            TextBox tq = field(gq, "API key", 90, 22, 190, c.QrzKey, true);
            Button bq = new Button { Text = "Check key", Location = new Point(400, 20), Size = new Size(90, 25) };
            Label lq = new Label { AutoSize = false, Location = new Point(16, 50), Size = new Size(470, 46) };
            // no paid QRZ subscription: the one log of the program (qso_log.adi) is imported by hand (QRZ logbook - Import); QRZ skips the QSOs it already has
            Button bqf = new Button { Text = "Import log (no subscription)", Location = new Point(500, 20), Size = new Size(160, 25) };
            gq.Controls.AddRange(new Control[] { cq, bq, lq, bqf });
            bqf.Click += (s, e) =>
            {
                try
                {
                    if (System.IO.File.Exists(OnlineLogs.LogFile)) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + OnlineLogs.LogFile + "\"");
                    else
                    {
                        lq.Text = "No QSO is logged yet. Every QSO goes to qso_log.adi; without a subscription import that file on logbook.qrz.com.";
                        System.Diagnostics.Process.Start("explorer.exe", "\"" + System.IO.Path.GetDirectoryName(OnlineLogs.LogFile) + "\"");
                    }
                    System.Diagnostics.Process.Start("https://logbook.qrz.com/");
                }
                catch { }
            };

            cq.CheckedChanged += (s, e) => { c.Qrz = cq.Checked; OnlineLogs.Save(); };
            tq.TextChanged += (s, e) => { c.QrzKey = tq.Text.Trim(); OnlineLogs.Save(); };
            bq.Click += (s, e) =>
            {
                bq.Enabled = false; lq.Text = "Checking...";
                string key = tq.Text.Trim();
                System.Threading.Tasks.Task.Run(() => { string r = OnlineLogs.QrzCheck(key); try { BeginInvoke(new Action(() => { lq.Text = r; bq.Enabled = true; })); } catch { } });
            };

            GroupBox ge = grp("eQSL.cc", 162, 80, 0);
            CheckBox ce = new CheckBox { Text = "Upload", AutoSize = true, Location = new Point(16, 24), Checked = c.Eqsl };
            TextBox teu = field(ge, "User", 90, 22, 110, c.EqslUser, false);
            Label lp = new Label { Text = "Password", AutoSize = true, Location = new Point(310, 25) };
            TextBox tep = new TextBox { Location = new Point(380, 22), Width = 110, Text = c.EqslPass, UseSystemPasswordChar = true };
            Label ln = new Label { Text = "QTH nickname (optional)", AutoSize = true, Location = new Point(16, 53) };
            TextBox ten = new TextBox { Location = new Point(160, 50), Width = 120, Text = c.EqslNick };
            ge.Controls.AddRange(new Control[] { ce, lp, tep, ln, ten });
            ce.CheckedChanged += (s, e) => { c.Eqsl = ce.Checked; OnlineLogs.Save(); };
            teu.TextChanged += (s, e) => { c.EqslUser = teu.Text.Trim(); OnlineLogs.Save(); };
            tep.TextChanged += (s, e) => { c.EqslPass = tep.Text; OnlineLogs.Save(); };
            ten.TextChanged += (s, e) => { c.EqslNick = ten.Text.Trim(); OnlineLogs.Save(); };

            GroupBox gc = grp("Club Log", 250, 130, 0);
            CheckBox cc = new CheckBox { Text = "Upload", AutoSize = true, Location = new Point(16, 24), Checked = c.Club };
            TextBox tct = field(gc, "API token", 90, 22, 300, c.ClubToken, true);
            Label lcc = new Label { Text = "Call sign", AutoSize = true, Location = new Point(90, 53) };
            TextBox tcc = new TextBox { Location = new Point(180, 50), Width = 110, Text = c.ClubCall };
            Label lcn = new Label { AutoSize = false, Location = new Point(16, 78), Size = new Size(640, 44), ForeColor = SystemColors.GrayText,
                Text = "The token is made in Club Log: Settings - API keys. The call sign is the one of your Club Log logbook (empty = the call sign of the FT8 / RTTY window)." };
            gc.Controls.AddRange(new Control[] { cc, lcc, tcc, lcn });
            cc.CheckedChanged += (s, e) => { c.Club = cc.Checked; OnlineLogs.Save(); };
            tct.TextChanged += (s, e) => { c.ClubToken = tct.Text.Trim(); OnlineLogs.Save(); };
            tcc.TextChanged += (s, e) => { c.ClubCall = tcc.Text.Trim().ToUpperInvariant(); OnlineLogs.Save(); };

            GroupBox gl = grp("LoTW (through TQSL)", 390, 128, 0);
            CheckBox cl = new CheckBox { Text = "Upload", AutoSize = true, Location = new Point(16, 24), Checked = c.Lotw };
            TextBox tlp = field(gl, "TQSL", 90, 22, 300, string.IsNullOrEmpty(c.TqslPath) ? OnlineLogs.FindTqsl() : c.TqslPath, false);
            TextBox tll = field(gl, "Station location", 90, 50, 190, c.TqslLocation, false);
            Button bl = new Button { Text = "Station locations...", Location = new Point(500, 48), Size = new Size(130, 25) };
            Label ll = new Label { AutoSize = false, Location = new Point(16, 78), Size = new Size(640, 44), ForeColor = SystemColors.GrayText,
                Text = "Needs TQSL with your certificate and a Station Location (name it above). TQSL signs and uploads; a password-protected certificate can't be used here." };
            gl.Controls.AddRange(new Control[] { cl, bl, ll });
            cl.CheckedChanged += (s, e) => { c.Lotw = cl.Checked; OnlineLogs.Save(); };
            tlp.TextChanged += (s, e) => { c.TqslPath = tlp.Text.Trim(); OnlineLogs.Save(); };
            tll.TextChanged += (s, e) => { c.TqslLocation = tll.Text.Trim(); OnlineLogs.Save(); };
            bl.Click += (s, e) =>
            {
                string exe = tlp.Text.Trim();
                try { if (System.IO.File.Exists(exe)) System.Diagnostics.Process.Start(exe, "-s"); } catch { }
            };

            // call sign look-up of the log bar: HamQTH and QRZ.com XML are asked too when their log-in is given (the other sources need none)
            GroupBox gk = grp("Call sign look-up (log bar)", 526, 106, 0);
            gk.Controls.Add(new Label { Text = "HamQTH (free account)", AutoSize = true, Location = new Point(16, 27) });
            TextBox thu = new TextBox { Location = new Point(160, 24), Width = 110, Text = c.HamQthUser };
            Label lhp = new Label { Text = "Password", AutoSize = true, Location = new Point(285, 27) };
            TextBox thp = new TextBox { Location = new Point(350, 24), Width = 110, Text = c.HamQthPass, UseSystemPasswordChar = true };
            gk.Controls.Add(new Label { Text = "QRZ.com XML (paid)", AutoSize = true, Location = new Point(16, 57) });
            TextBox tqu = new TextBox { Location = new Point(160, 54), Width = 110, Text = c.QrzXmlUser };
            Label lqp = new Label { Text = "Password", AutoSize = true, Location = new Point(285, 57) };
            TextBox tqp = new TextBox { Location = new Point(350, 54), Width = 110, Text = c.QrzXmlPass, UseSystemPasswordChar = true };
            Label lkn = new Label { AutoSize = false, Location = new Point(16, 82), Size = new Size(640, 20), ForeColor = SystemColors.GrayText,
                Text = "Always asked, no log-in needed: callook.info and HamDB (US), RadioID.net, the country table and the program's own log." };
            gk.Controls.AddRange(new Control[] { thu, lhp, thp, tqu, lqp, tqp, lkn });
            thu.TextChanged += (s, e) => { c.HamQthUser = thu.Text.Trim(); OnlineLogs.Save(); };
            thp.TextChanged += (s, e) => { c.HamQthPass = thp.Text; OnlineLogs.Save(); };
            tqu.TextChanged += (s, e) => { c.QrzXmlUser = tqu.Text.Trim(); OnlineLogs.Save(); };
            tqp.TextChanged += (s, e) => { c.QrzXmlPass = tqp.Text; OnlineLogs.Save(); };

            Label st = new Label { AutoSize = false, Location = new Point(12, 642), Size = new Size(640, 70) };
            pg.Controls.Add(st);
            Timer tm = new Timer { Interval = 1000 };
            tm.Tick += (s, e) =>
            {
                if (!pg.Visible) return;
                st.Text = "Waiting in the queue: " + OnlineLogs.QueueLength + "\r\n" +
                          string.Join("\r\n", OnlineLogs.Services.Select(x => x + ": " + OnlineLogs.Status(x)).Where(x => !x.EndsWith(": ")));
            };
            tm.Start();
        }

        public void BrickAddDigiModesTab()
        {
            if (tpBrickDigi != null) return;
            tpBrickDigi = new TabPage("DIGI MODES") { Name = "tpBrickDigiModes", BackColor = SystemColors.Control };
            TabControl tc = new TabControl { Name = "brickTcDigiModes", Dock = DockStyle.Fill };
            TabPage ft = new TabPage("FT8/FT4") { BackColor = SystemColors.Control, AutoScroll = true };
            TabPage rtty = new TabPage("RTTY") { BackColor = SystemColors.Control };
            TabPage fdv = new TabPage("FreeDV") { BackColor = SystemColors.Control };
            tc.TabPages.AddRange(new[] { ft, rtty, fdv });
            tpBrickDigi.Controls.Add(tc);

            // FT8 / FT4: Network Services
            GroupBox grp = new GroupBox { Text = "Network Services", Location = new Point(10, 10), Size = new Size(680, 128) };
            brickChkPsk = new CheckBox { Name = "brickChkFtPsk", Text = "Enable PSK Reporter Spotting", AutoSize = true, Location = new Point(16, 26) };
            brickChkPsk.Checked = console.FtPskEnabled;
            brickChkPsk.CheckedChanged += (s, e) => { console.FtSetPsk(brickChkPsk.Checked); brickPskStatus.Text = "Status: " + console.FtPskStatus; };
            Label info = new Label
            {
                AutoSize = false, Location = new Point(34, 50), Size = new Size(630, 44),
                Text = "Sends the stations decoded in FT8 / FT4 (call sign, locator, SNR, frequency, mode and time of the signal), with your call sign and " +
                       "locator from the FT8 / FT4 window, to pskreporter.info. A report goes out about every five minutes while FT8 / FT4 is running."
            };
            brickPskStatus = new Label { AutoSize = false, Location = new Point(34, 98), Size = new Size(630, 20), Text = "Status: " + console.FtPskStatus };
            grp.Controls.AddRange(new Control[] { brickChkPsk, info, brickPskStatus });
            ft.Controls.Add(grp);

            // FT8 / FT4: stations that are not answered
            GroupBox gb = new GroupBox { Text = "Stations that are not answered", Location = new Point(10, 146), Size = new Size(680, 260) };
            ComboBox cb = new ComboBox { Location = new Point(16, 54), Width = 250, DropDownStyle = ComboBoxStyle.DropDown, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
            try { cb.Items.AddRange(CountryData.AllCountries().ToArray()); } catch { }
            Button add = new Button { Text = "Add", Location = new Point(274, 52), Size = new Size(70, 25) };
            ListBox lb = new ListBox { Location = new Point(16, 88), Size = new Size(328, 96), IntegralHeight = false };
            Button rem = new Button { Text = "Remove", Location = new Point(354, 88), Size = new Size(80, 25) };
            Label ghelp = new Label
            {
                AutoSize = false, Location = new Point(16, 20), Size = new Size(650, 30),
                Text = "Choose a country (or type a call sign): the stations of these countries are shown dimmed in the lists, can't be clicked and are never answered by the auto-sequence."
            };
            Label gnote = new Label
            {
                AutoSize = false, Location = new Point(354, 120), Size = new Size(312, 92), ForeColor = SystemColors.GrayText,
                Text = "A call sign entry works too: \"3Y0K\" is that call only, \"3Y*\" is every call starting with 3Y. Use it for expedition calls and new prefixes: the country table inside the program is from March 2026 and doesn't know them. A call the table doesn't know is never blocked."
            };
            CheckBox unk = new CheckBox { Text = "Do not answer stations whose country is unknown to the table (hashed calls, new prefixes, expeditions)", AutoSize = false, Size = new Size(650, 34), Location = new Point(16, 216), TextAlign = ContentAlignment.TopLeft, CheckAlign = ContentAlignment.TopLeft };
            unk.Checked = console.FtBlockUnknown;
            unk.CheckedChanged += (s, e) => console.FtBlockUnknown = unk.Checked;
            Button upd = new Button { Text = "Update prefix table", Location = new Point(354, 52), Size = new Size(140, 25) };
            Label updInfo = new Label { AutoSize = false, Location = new Point(500, 52), Size = new Size(176, 28), ForeColor = SystemColors.GrayText, Text = CountryData.TableInfo };
            upd.Click += (s, e) =>
            {
                upd.Enabled = false; updInfo.Text = "Downloading...";
                System.Threading.Tasks.Task.Run(() =>
                {
                    string msg = CountryData.UpdateFromWeb();
                    try { BeginInvoke(new Action(() => { updInfo.Text = msg; upd.Enabled = true; })); } catch { }
                });
            };
            Action fill = () => { lb.Items.Clear(); foreach (string s in console.FtBlockedCountries) lb.Items.Add(s); };
            add.Click += (s, e) =>
            {
                string t = cb.Text.Trim();
                if (t.Length == 0) return;
                // "Russia" is several entries of the table (European, Asiatic, Kaliningrad...): a name that is part of country names adds all of them
                if (t.Length >= 4 && t.IndexOf(' ') < 0 && !t.Any(char.IsDigit) && !t.EndsWith("*"))
                {
                    List<string> part = new List<string>();
                    foreach (object o in cb.Items) if (((string)o).IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) part.Add((string)o);
                    if (part.Count > 0 && !part.Exists(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)))
                    {
                        foreach (string x in part) console.FtBlockAdd(x);
                        cb.Text = ""; fill(); updInfo.Text = "Added: " + string.Join(", ", part);
                        return;
                    }
                }
                foreach (object o in cb.Items) if (string.Equals((string)o, t, StringComparison.OrdinalIgnoreCase)) { t = (string)o; break; }
                if (t.IndexOf(' ') < 0 && !cb.Items.Contains(t)) t = t.ToUpperInvariant();            // a call sign or prefix
                console.FtBlockAdd(t); cb.Text = ""; fill();
            };
            rem.Click += (s, e) => { if (lb.SelectedItem != null) { console.FtBlockRemove((string)lb.SelectedItem); fill(); } };
            fill();
            gb.Controls.AddRange(new Control[] { ghelp, cb, add, lb, rem, gnote, unk, upd, updInfo });
            ft.Controls.Add(gb);

            // FT8 / FT4: time from an NTP server (the PC clock is not changed, the slot timing is corrected by the measured offset)
            GroupBox gt = new GroupBox { Text = "Time (NTP)", Location = new Point(10, 414), Size = new Size(680, 130) };
            Label tinfo = new Label
            {
                AutoSize = false, Location = new Point(16, 20), Size = new Size(650, 30),
                Text = "FT8 / FT4 need the time to within about a second. The offset of this PC clock to an NTP server is measured and used for the slots; the Windows clock itself is not changed."
            };
            Label tsrv = new Label { AutoSize = true, Location = new Point(16, 59), Text = "NTP server" };
            TextBox tbox = new TextBox { Location = new Point(92, 56), Width = 220, Text = BrickNtp.Server };
            Button tsync = new Button { Text = "Sync now", Location = new Point(322, 54), Size = new Size(90, 25) };
            CheckBox tauto = new CheckBox { Text = "Measure at start and every 30 minutes", AutoSize = true, Location = new Point(430, 58), Checked = BrickNtp.Auto };
            Label tstat = new Label { AutoSize = false, Location = new Point(16, 92), Size = new Size(650, 30), Text = BrickNtp.Status };
            tbox.Leave += (s, e) => { string v = tbox.Text.Trim(); if (v.Length > 0) { BrickNtp.Server = v; BrickNtp.Save(); } };
            tauto.CheckedChanged += (s, e) => { BrickNtp.Auto = tauto.Checked; BrickNtp.Save(); };
            tsync.Click += (s, e) =>
            {
                string v = tbox.Text.Trim();
                if (v.Length > 0) { BrickNtp.Server = v; BrickNtp.Save(); }
                tsync.Enabled = false; tstat.Text = "Asking " + BrickNtp.Server + "...";
                BrickNtp.SyncAsync(msg => { try { BeginInvoke(new Action(() => { tstat.Text = msg; tsync.Enabled = true; })); } catch { } });
            };
            gt.Controls.AddRange(new Control[] { tinfo, tsrv, tbox, tsync, tauto, tstat });
            ft.Controls.Add(gt);

            // FT8 / FT4: the kind of CQ (window and Auto CQ)
            GroupBox gq = new GroupBox { Text = "CQ call (CQ button and Auto CQ)", Location = new Point(10, 552), Size = new Size(680, 182) };
            Label qinfo = new Label
            {
                AutoSize = false, Location = new Point(16, 20), Size = new Size(650, 30),
                Text = "A plain CQ is answered by everybody. A directed CQ (CQ DX, CQ EU, CQ DL ...) asks only the stations of that part of the world to answer."
            };
            Label qk = new Label { AutoSize = true, Location = new Point(16, 59), Text = "Kind" };
            ComboBox qmode = new ComboBox { Location = new Point(60, 56), Width = 190, DropDownStyle = ComboBoxStyle.DropDownList };
            qmode.Items.AddRange(new object[] { "Plain CQ", "CQ DX (other continents)", "CQ continent", "CQ my country", "CQ code of my own" });
            Label qc = new Label { AutoSize = true, Location = new Point(268, 59), Text = "Continent" };
            ComboBox qcont = new ComboBox { Location = new Point(334, 56), Width = 70, DropDownStyle = ComboBoxStyle.DropDownList };
            qcont.Items.AddRange(new object[] { "EU", "NA", "SA", "AS", "AF", "OC", "AN" });
            Label qo = new Label { AutoSize = true, Location = new Point(424, 59), Text = "Code" };
            TextBox qcode = new TextBox { Location = new Point(462, 56), Width = 60, MaxLength = 4, CharacterCasing = CharacterCasing.Upper };
            Label qprev = new Label { AutoSize = false, Location = new Point(16, 94), Size = new Size(650, 22), ForeColor = SystemColors.GrayText };
            Label qnote = new Label
            {
                AutoSize = false, Location = new Point(16, 118), Size = new Size(650, 28), ForeColor = SystemColors.GrayText,
                Text = "Code: 1 to 4 letters (a country prefix such as DL or UA, a region, POTA, TEST) or 3 digits. \"My country\" and \"CQ continent - own\" use the call sign table."
            };
            bool qsync = false;
            Action qrefresh = () =>
            {
                qsync = true;
                qmode.SelectedIndex = console.FtCqMode;
                qcont.SelectedItem = console.FtCqArg; if (qcont.SelectedIndex < 0) qcont.SelectedItem = "EU";
                qcode.Text = console.FtCqMode == 4 ? console.FtCqArg : qcode.Text;
                qcont.Enabled = console.FtCqMode == 2; qcode.Enabled = console.FtCqMode == 4;
                string h = console.FtCqHead();
                string my = console.FtMyCallText.Length > 0 ? console.FtMyCallText : "MYCALL";
                string tail = console.FtCqMode == 3 && console.FtCqWord().Length == 0 ? "   (the call sign table does not know your country: plain CQ)" : "";
                qprev.Text = "The CQ message: " + h + my + " JO42" + tail;
                qsync = false;
            };
            qmode.SelectedIndexChanged += (s, e) => { if (qsync || qmode.SelectedIndex < 0) return; console.FtCqMode = qmode.SelectedIndex; if (qmode.SelectedIndex == 2) { string mcont = console.FtMyContinent(); if (mcont.Length > 0 && qcont.Items.Contains(mcont)) console.FtCqArg = mcont; } qrefresh(); };
            qcont.SelectedIndexChanged += (s, e) => { if (qsync || qcont.SelectedItem == null) return; console.FtCqArg = (string)qcont.SelectedItem; qrefresh(); };
            qcode.TextChanged += (s, e) => { if (qsync) return; string v = qcode.Text.Trim(); bool ok = v.Length > 0 && v.Length <= 4 && (v.All(ch => ch >= 'A' && ch <= 'Z' || ch >= 'a' && ch <= 'z') || (v.Length == 3 && v.All(char.IsDigit))); if (ok) { console.FtCqArg = v; qrefresh(); } };
            qrefresh();
            Label qm = new Label { AutoSize = true, Location = new Point(16, 154), Text = "Tries without an answer (Auto CQ, Auto-sequence)" };
            NumericUpDown qmax = new NumericUpDown { Location = new Point(330, 151), Width = 60, Minimum = 1, Maximum = 99, Value = console.FtCqMax };
            qmax.ValueChanged += (s, e) => console.FtCqMax = (int)qmax.Value;
            gq.Controls.AddRange(new Control[] { qm, qmax });
            gq.Controls.AddRange(new Control[] { qinfo, qk, qmode, qc, qcont, qo, qcode, qprev, qnote });
            ft.Controls.Add(gq);

            rtty.Controls.Add(new Label { AutoSize = false, Location = new Point(12, 14), Size = new Size(680, 40), Text = "The RTTY settings (shift, baud, reverse, AFC, squelch, TX level) are in the RTTY window: DIGI menu - RTTY." });
            fdv.Controls.Add(new Label { AutoSize = false, Location = new Point(12, 14), Size = new Size(680, 40), Text = "The FreeDV settings (call sign, version, noise reduction, AGC, equalizer, Reporter) are in the FreeDV window: the Settings button of the FreeDV strip." });

            // automatic RX level of the digital modes
            TabPage lv = new TabPage("RX level") { BackColor = SystemColors.Control };
            tc.TabPages.Add(lv);
            CheckBox cal = new CheckBox { Text = "Automatic RX level for the digital modes (FT8 / FT4, RTTY, CW, FreeDV)", AutoSize = true, Location = new Point(16, 16), Checked = console.DigiAutoLevel };
            cal.CheckedChanged += (s, e) => console.DigiAutoLevel = cal.Checked;
            lv.Controls.Add(cal);
            lv.Controls.Add(new Label
            {
                AutoSize = false, Location = new Point(34, 44), Size = new Size(640, 110),
                Text = "The audio the decoders get comes from the receiver's AGC, and its level is different on every band. When the peaks of that audio come within 3 dB " +
                       "of full scale (the CLIP indicator of FreeDV), the level the decoders get is lowered in steps of 2 dB, down to -30 dB; when the peaks stay low it is " +
                       "raised again, never above the level of the receiver. What you hear and the AGC are not changed. For FreeDV the step is added to \"RX level (dB)\" " +
                       "of the FreeDV window, for the others it is applied to the copy of the audio the decoders read."
            });

            // name and QTH sent by the Report macro of the CW / RTTY window
            TabPage mc = new TabPage("CW / RTTY macros") { BackColor = SystemColors.Control };
            tc.TabPages.Add(mc);
            mc.Controls.Add(new Label { Text = "My name", AutoSize = true, Location = new Point(16, 19) });
            TextBox tnm = new TextBox { Location = new Point(110, 16), Width = 160, Text = console._digiMyName };
            mc.Controls.Add(new Label { Text = "My QTH", AutoSize = true, Location = new Point(16, 49) });
            TextBox tqt = new TextBox { Location = new Point(110, 46), Width = 160, Text = console._digiMyQth };
            tnm.TextChanged += (s, e) => { console._digiMyName = tnm.Text.Trim().ToUpperInvariant(); console.digiSaveSettings(); };
            tqt.TextChanged += (s, e) => { console._digiMyQth = tqt.Text.Trim().ToUpperInvariant(); console.digiSaveSettings(); };
            mc.Controls.Add(tnm); mc.Controls.Add(tqt);
            mc.Controls.Add(new Label { AutoSize = false, Location = new Point(16, 80), Size = new Size(640, 40),
                Text = "The Report button of the CW and RTTY windows sends \"NAME <name> QTH <QTH>\" with these values." });

            BrickBuildOnlineLogsPage(tc);

            tcGeneral.TabPages.Add(tpBrickDigi);       // the last page, after Navigation

            // Updates: automatic check of the GitHub releases (BrickUpdate.cs)
            TabPage up = new TabPage("Updates") { Name = "tpBrickUpdates", BackColor = SystemColors.Control };
            CheckBox cu = new CheckBox { Text = "Check for new versions automatically", AutoSize = true, Location = new Point(16, 18), Checked = console.UpdateAuto };
            cu.CheckedChanged += (s, e) => console.UpdateAuto = cu.Checked;
            Button bu = new Button { Text = "Check now", Location = new Point(16, 50), Size = new Size(110, 26) };
            Label lu = new Label { AutoSize = false, Location = new Point(136, 54), Size = new Size(540, 20), Text = "Installed: " + BrickBranding.Version };
            bu.Click += (s, e) => { console.updCheck(true); };
            Timer tu = new Timer { Interval = 700 };
            tu.Tick += (s, e) => { if (up.Visible && !string.IsNullOrEmpty(console.UpdateStatus) && lu.Text != console.UpdateStatus) lu.Text = console.UpdateStatus; };
            tu.Start();
            up.Controls.AddRange(new Control[] { cu, bu, lu, new Label { AutoSize = false, Location = new Point(16, 90), Size = new Size(660, 50),
                Text = "When a newer release is on GitHub, the status bar shows \"Update x.y.z available\"; click it to read what changed, download the installer or update." } });
            tcSetup.TabPages.Add(up);          // top row of Setup, after Tests

            // DX Cluster: call signs on the panadapter (BrickCluster.cs, BrickClusterDraw.cs)
            TabPage dx = new TabPage("DX Cluster") { Name = "tpBrickDxCluster", BackColor = SystemColors.Control, AutoScroll = true };
            CheckBox dOn = new CheckBox { Text = "Show DX cluster spots on the spectrum (the DXC button next to 3D)", AutoSize = true, Location = new Point(16, 14), Checked = DxCluster.Enabled };
            dx.Controls.Add(new Label { Text = "Server", AutoSize = true, Location = new Point(16, 48) });
            ComboBox dPre = new ComboBox { Location = new Point(110, 44), Width = 300, DropDownStyle = ComboBoxStyle.DropDownList };
            dPre.Items.Add("Custom");
            foreach (string[] p in DxCluster.Presets) dPre.Items.Add(p[0]);
            dx.Controls.Add(new Label { Text = "Host / port", AutoSize = true, Location = new Point(16, 78) });
            TextBox dHost = new TextBox { Location = new Point(110, 74), Width = 220, Text = DxCluster.Host };
            NumericUpDown dPort = new NumericUpDown { Location = new Point(338, 74), Width = 72, Minimum = 1, Maximum = 65535, Value = Math.Max(1, Math.Min(65535, DxCluster.Port)) };
            dx.Controls.Add(new Label { Text = "Log in as", AutoSize = true, Location = new Point(16, 108) });
            TextBox dLogin = new TextBox { Location = new Point(110, 104), Width = 110, Text = DxCluster.Login, CharacterCasing = CharacterCasing.Upper };
            dx.Controls.Add(new Label { Text = "empty = the call sign of the FT8 / RTTY / CW window", AutoSize = true, ForeColor = SystemColors.GrayText, Location = new Point(230, 108) });
            Button dApply = new Button { Text = "Apply and reconnect", Location = new Point(110, 136), Size = new Size(150, 26) };
            Button dClear = new Button { Text = "Clear spots", Location = new Point(268, 136), Size = new Size(110, 26) };
            Label dStat = new Label { AutoSize = false, Location = new Point(16, 170), Size = new Size(660, 20), Text = "Status: " + DxCluster.Status };

            GroupBox dg = new GroupBox { Text = "Labels", Location = new Point(10, 198), Size = new Size(680, 130) };
            dg.Controls.Add(new Label { Text = "Show spots for the last", AutoSize = true, Location = new Point(16, 26) });
            NumericUpDown dAge = new NumericUpDown { Location = new Point(150, 22), Width = 60, Minimum = 1, Maximum = 720, Value = Math.Max(1, Math.Min(720, DxCluster.MaxAgeMin)) };
            dg.Controls.Add(new Label { Text = "minutes", AutoSize = true, Location = new Point(216, 26) });
            dg.Controls.Add(new Label { Text = "Rows of labels", AutoSize = true, Location = new Point(300, 26) });
            NumericUpDown dRows = new NumericUpDown { Location = new Point(392, 22), Width = 50, Minimum = 1, Maximum = 8, Value = Math.Max(1, Math.Min(8, DxCluster.Rows)) };
            CheckBox dCw = new CheckBox { Text = "CW", AutoSize = true, Location = new Point(16, 58), Checked = DxCluster.ShowCw, ForeColor = Color.FromArgb(190, 130, 20) };
            CheckBox dPh = new CheckBox { Text = "Phone", AutoSize = true, Location = new Point(76, 58), Checked = DxCluster.ShowPhone, ForeColor = Color.FromArgb(30, 150, 60) };
            CheckBox dDg = new CheckBox { Text = "Digital", AutoSize = true, Location = new Point(150, 58), Checked = DxCluster.ShowDigital, ForeColor = Color.FromArgb(130, 70, 200) };
            CheckBox dUn = new CheckBox { Text = "Mode not given", AutoSize = true, Location = new Point(230, 58), Checked = DxCluster.ShowUnknown };
            CheckBox dFq = new CheckBox { Text = "Frequency after the call sign", AutoSize = true, Location = new Point(16, 88), Checked = DxCluster.ShowFreq };
            dg.Controls.AddRange(new Control[] { dAge, dRows, dCw, dPh, dDg, dUn, dFq });
            dx.Controls.Add(new Label { AutoSize = false, Location = new Point(16, 336), Size = new Size(660, 60), ForeColor = SystemColors.GrayText,
                Text = "A click on a label tunes the receiver to the spot. Colours: CW orange, phone green, digital violet, mode not given white; older spots fade. " +
                       "The Reverse Beacon Network entries show what skimmers hear (CW / RTTY, or FT8 / FT4), the others are spots made by operators." });

            dx.Controls.AddRange(new Control[] { dOn, dPre, dHost, dPort, dLogin, dApply, dClear, dStat, dg });

            int hit = 0;
            for (int i = 0; i < DxCluster.Presets.Length; i++) if (DxCluster.Presets[i][1] == DxCluster.Host && DxCluster.Presets[i][2] == DxCluster.Port.ToString()) hit = i + 1;
            dPre.SelectedIndex = hit;
            dPre.SelectedIndexChanged += (s, e) =>
            {
                if (dPre.SelectedIndex <= 0) return;
                string[] p = DxCluster.Presets[dPre.SelectedIndex - 1];
                dHost.Text = p[1]; dPort.Value = int.Parse(p[2]);
            };
            dOn.CheckedChanged += (s, e) => { console.BrickDxClusterOn = dOn.Checked; };
            dApply.Click += (s, e) =>
            {
                DxCluster.Host = dHost.Text.Trim().Length > 0 ? dHost.Text.Trim() : DxCluster.Host;
                DxCluster.Port = (int)dPort.Value;
                DxCluster.Login = dLogin.Text.Trim().ToUpperInvariant();
                console.BrickDxClusterChanged(true);
            };
            dClear.Click += (s, e) => DxCluster.Clear();
            dAge.ValueChanged += (s, e) => { DxCluster.MaxAgeMin = (int)dAge.Value; console.BrickDxClusterChanged(false); };
            dRows.ValueChanged += (s, e) => { DxCluster.Rows = (int)dRows.Value; console.BrickDxClusterChanged(false); };
            EventHandler flt = (s, e) =>
            {
                DxCluster.ShowCw = dCw.Checked; DxCluster.ShowPhone = dPh.Checked; DxCluster.ShowDigital = dDg.Checked; DxCluster.ShowUnknown = dUn.Checked; DxCluster.ShowFreq = dFq.Checked;
                console.BrickDxClusterChanged(false);
            };
            dCw.CheckedChanged += flt; dPh.CheckedChanged += flt; dDg.CheckedChanged += flt; dUn.CheckedChanged += flt; dFq.CheckedChanged += flt;
            Timer dt = new Timer { Interval = 800 };
            dt.Tick += (s, e) =>
            {
                if (!dx.Visible) return;
                string t = "Status: " + DxCluster.Status + (DxCluster.Enabled ? "   (" + DxCluster.Count() + " spots held)" : "");
                if (dStat.Text != t) dStat.Text = t;
                if (dOn.Checked != DxCluster.Enabled) dOn.Checked = DxCluster.Enabled;
            };
            dt.Start();
            tcSetup.TabPages.Add(dx);          // top row of Setup, after Tests

            // the status line follows the reporter while the tab is shown
            brickDigiTimer = new Timer { Interval = 1000 };
            brickDigiTimer.Tick += (s, e) =>
            {
                if (!tpBrickDigi.Visible) return;
                string t = "Status: " + console.FtPskStatus;
                if (brickPskStatus.Text != t) brickPskStatus.Text = t;
                bool on = console.FtPskEnabled;
                if (brickChkPsk.Checked != on) brickChkPsk.Checked = on;
            };
            brickDigiTimer.Start();
        }
    }
}
