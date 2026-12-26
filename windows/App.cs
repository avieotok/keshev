using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net.Mail;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("קשב - הקלטת שיחות")]
[assembly: AssemblyProduct("קשב")]
[assembly: AssemblyCompany("אבידן קוטאי")]
[assembly: AssemblyDescription("הקלטה, תמלול ושליחה במייל")]
[assembly: AssemblyVersion("1.4.0.0")]

namespace Keshev
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        public static bool Relaunch;
        [STAThread]
        static void Main(string[] args)
        {
            // אם מותקנת כבר גרסה חדשה יותר, מפעילים אותה ולא את הקובץ הישן משולחן העבודה
            try
            {
                if (!string.Equals(Application.ExecutablePath, Paths.InstalledExe, StringComparison.OrdinalIgnoreCase) && File.Exists(Paths.InstalledExe) && Updater.Of(Paths.InstalledExe) > Updater.Mine)
                { Process.Start(Paths.InstalledExe, string.Join(" ", args)); return; }
            }
            catch (BadImageFormatException) { }
            catch (IOException) { }
            bool background = Array.IndexOf(args, "--background") >= 0;
            bool first;
            using (var mutex = new Mutex(true, "Local\\Keshev_single", out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\Keshev_show"))
            {
                if (!first) { if (!background) show.Set(); return; } // כבר רץ: רק פותחים את החלון
                try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
                System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Ui.Error(null, "משהו השתבש: " + e.Exception.Message);
                Paths.Ensure();
                var hub = new Hub(show, background);
                Application.Run(new ApplicationContext());
                GC.KeepAlive(hub);
                GC.KeepAlive(mutex);
            }
            if (Relaunch) Process.Start(Paths.InstalledExe, "--background"); // אחרי ששחררנו את המקום לגרסה החדשה
        }
    }

    // הלב של האפליקציה: רץ ברקע בלי חלון, מקשיב לקיצור המקשים
    class Hub : Form
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        public Settings Set = Settings.Load();
        public Recorder Mic = new Recorder();
        public readonly Dictionary<string, string> Failed = new Dictionary<string, string>();
        public string Busy = ""; public int BusyPercent = -1; public string BusyId;
        public string SetupError = "";
        public Rec Live; public string LiveText = "";   // השיחה שמתומללת תוך כדי הקלטה
        long livePos; bool liveBusy;
        public event Action Changed;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly LinkedList<KeyValuePair<Rec, string>> queue = new LinkedList<KeyValuePair<Rec, string>>();
        readonly ToolStripMenuItem miRec;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Icon idle = Art.TrayIcon(false), live = Art.TrayIcon(true);
        MainForm win; bool worker, downloading, quietWarned, exiting;
        public bool Downloading { get { return downloading; } }

        public Hub(EventWaitHandle show, bool background)
        {
            ShowInTaskbar = false;
            var h = Handle; // יוצר חלון סמוי שמקבל את קיצורי המקשים
            Mic.Finished = (r, err) => Post(() => OnRecorded(r, err));
            var menu = new ContextMenuStrip { RightToLeft = RightToLeft.Yes };
            miRec = new ToolStripMenuItem("התחל הקלטה", null, (s, e) => Toggle());
            menu.Items.Add(miRec);
            menu.Items.Add("השיחות שלי", null, (s, e) => ShowWindow());
            menu.Items.Add("הגדרות", null, (s, e) => { ShowWindow(); win.OpenSettings(); });
            menu.Items.Add("בדוק אם יש עדכון", null, (s, e) => CheckUpdate(true));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("יציאה", null, (s, e) => Quit());
            tray.ContextMenuStrip = menu; tray.Icon = idle; tray.Text = "קשב - מוכן"; tray.Visible = true;
            tray.DoubleClick += (s, e) => ShowWindow();
            tick.Tick += (s, e) => OnTick();
            SystemEvents.SessionEnding += (s, e) => Mic.StopAndWait();
            var t = new Thread(() => { while (true) { show.WaitOne(); Post(ShowWindow); } }) { IsBackground = true };
            t.Start();

            bool firstRun = !File.Exists(Paths.Settings);
            Install();
            if (firstRun) Set.Save();
            var bad = BindKeys();
            new Thread(() =>
            {
                try { Engine.Unpack(); } catch (Exception e) { SetupError = "לא ניתן להתקין את מנוע התמלול: " + e.Message; }
                Post(() => { foreach (var r in Rec.All()) if (!r.HasText && !r.Only) Enqueue(r, Set.Language); Raise(); });
            }) { IsBackground = true }.Start();
            Updater.Clean();
            upTick.Tick += (s, e) => UpdateTick(); upTick.Start();
            if (!background) ShowWindow();
            if (bad != "") Notify("קיצור מקשים תפוס", bad + "\nבחר קיצור אחר בהגדרות.", true);
        }

        // ---- עדכון עצמי: מוריד ברקע, ומחליף רק כשלא מקליטים, לא מתמללים והחלון סגור ----
        readonly System.Windows.Forms.Timer upTick = new System.Windows.Forms.Timer { Interval = 20000 };
        string staged; bool checking; DateTime lastCheck = DateTime.MinValue;
        void UpdateTick()
        {
            if (staged != null)
            {
                if (Mic.Active || Live != null || liveBusy || worker || downloading || mailing > 0 || exiting || (win != null && win.Visible)) return;
                var v = staged; staged = null;
                try { Updater.Swap(); }
                catch (Exception e)
                {
                    if (!(e is IOException) && !(e is UnauthorizedAccessException)) throw;
                    Set.AutoUpdate = false; Set.Save(); Notify("יש גרסה חדשה", "גרסה " + v + " לא הותקנה לבד. הורד אותה מהדף avieotok.github.io/keshev", true); return;
                }
                Program.Relaunch = true; exiting = true; UnbindKeys(); tray.Visible = false; Application.Exit();
            }
            else if (Set.AutoUpdate && (DateTime.UtcNow - lastCheck).TotalHours > 6) CheckUpdate(false);
        }
        void CheckUpdate(bool byHand)
        {
            if (checking || staged != null) { if (byHand) Notify("קשב", "העדכון כבר ירד. הוא יותקן כשהחלון סגור.", false); return; }
            checking = true; lastCheck = DateTime.UtcNow;
            new Thread(() =>
            {
                string v = null, err = null;
                try { v = Updater.Fetch(); } catch (Exception e) { err = e.Message; }
                Post(() =>
                {
                    checking = false; staged = v;
                    if (byHand) Notify("קשב", err != null ? "לא ניתן לבדוק עדכונים: " + err : v == null ? "יש לך את הגרסה האחרונה (" + Updater.Mine.ToString(2) + ")." : "גרסה " + v + " ירדה. היא תותקן לבד כשהחלון סגור.", err != null);
                    if (v != null) UpdateTick();
                });
            }) { IsBackground = true }.Start();
        }
        int mailing;

        public void Post(Action a) { try { BeginInvoke(a); } catch (InvalidOperationException) { } }
        void Raise() { if (Changed != null) Changed(); }

        // מעתיק את התוכנה לתיקייה קבועה ומפעיל אותה עם Windows
        public void Install()
        {
            try
            {
                var me = Application.ExecutablePath;
                if (!string.Equals(me, Paths.InstalledExe, StringComparison.OrdinalIgnoreCase)) File.Copy(me, Paths.InstalledExe, true);
                using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (Set.StartWithWindows) k.SetValue("Keshev", "\"" + Paths.InstalledExe + "\" --background");
                    else k.DeleteValue("Keshev", false);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public string BindKeys()
        {
            UnregisterHotKey(Handle, 1); UnregisterHotKey(Handle, 2);
            string bad = "";
            if (!RegisterHotKey(Handle, 1, Set.RecMods | 0x4000, Set.RecKey)) bad = "הקיצור " + Ui.KeyName(Set.RecMods, Set.RecKey) + " כבר בשימוש של תוכנה אחרת.";
            if (!RegisterHotKey(Handle, 2, Set.OpenMods | 0x4000, Set.OpenKey)) bad += (bad == "" ? "" : "\n") + "הקיצור " + Ui.KeyName(Set.OpenMods, Set.OpenKey) + " כבר בשימוש של תוכנה אחרת.";
            return bad;
        }
        public void UnbindKeys() { UnregisterHotKey(Handle, 1); UnregisterHotKey(Handle, 2); }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312) { if (m.WParam.ToInt32() == 1) Toggle(); else ShowWindow(); return; }
            base.WndProc(ref m);
        }
        protected override void SetVisibleCore(bool v) { base.SetVisibleCore(false); }

        public void Toggle()
        {
            if (Mic.Active) { Mic.Stop(); return; }
            Player.Stop();
            quietWarned = false;
            Mic.Start(Set.MaxMinutes);
            tray.Icon = live; tray.Text = "קשב - מקליט"; miRec.Text = "עצור הקלטה";
            if (!Set.RecordOnly && SetupError == "" && Model.For(Set.Language).Ready) { Live = Mic.Current; LiveText = ""; livePos = 0; }
            tick.Start(); Raise();
        }
        // ---- תמלול חי: כל פעם לוקח את כל מה שהוקלט מאז הקטע הקודם, כך שגם מחשב איטי לא נתקע ----
        void PumpLive()
        {
            var r = Live;
            if (r == null || liveBusy || worker || exiting) return;
            bool done = !Mic.Active; long from = livePos, total = done ? (long)(r.Length.TotalSeconds * 32000) / 2 * 2 : Mic.Recorded;
            if (!done && total - from < 32000 * (from == 0 ? 6 : 10)) return;
            if (done && total - from < 16000) { EndLive(r); return; }
            liveBusy = true; var model = Model.For(Set.Language);
            new Thread(() =>
            {
                string t = null; long end = total;
                try { if (!done) end = Wav.Cut(r.Wav, from, total); t = Engine.Transcribe(r, model, from, end, p => { }); }
                catch (Exception) { }
                Post(() =>
                {
                    liveBusy = false;
                    if (Live != r) { Pump(); PumpLive(); return; }
                    if (t == null) { Live = null; if (!Mic.Active) Enqueue(r, Set.Language); Raise(); return; } // לא הצליח תוך כדי: מתמללים הכל בסוף
                    livePos = end; if (t != "") LiveText += (LiveText == "" ? "" : "\r\n") + t;
                    PumpLive(); Raise();
                });
            }) { IsBackground = true }.Start();
        }
        void EndLive(Rec r)
        {
            Live = null; Saved(r, LiveText == "" ? "(לא זוהה דיבור בהקלטה)" : LiveText);
            Raise(); Pump();
        }
        void Saved(Rec r, string text)
        {
            if (!File.Exists(r.Wav)) return;
            r.Text = text;
            if (Set.AutoMail && Set.GmailReady && Set.MailTo != "") Send(r, Set.MailTo, null);
            if (win != null) win.TextArrived(r.Id);
        }
        void OnTick()
        {
            if (!Mic.Active) return;
            PumpLive();
            var len = DateTime.Now - Mic.Started;
            tray.Text = "קשב - מקליט " + Rec.Clock(len);
            // מיקרופון מושתק או חסום נותן שקט מוחלט
            if (!quietWarned && len.TotalSeconds > 4 && Mic.Peak < 8)
            {
                quietWarned = true;
                Notify("המיקרופון לא קולט", "ההקלטה פועלת אבל לא נשמע כלום. בדוק שהמיקרופון מחובר, לא מושתק ומותר לשימוש.", true);
            }
            Raise();
        }
        void OnRecorded(Rec r, string err)
        {
            tick.Stop(); tray.Icon = idle; tray.Text = "קשב - מוכן"; miRec.Text = "התחל הקלטה";
            if (err != null) Notify("בעיה בהקלטה", err, true);
            if (File.Exists(r.Wav))
            {
                if (r.Length.TotalSeconds < 1) { Live = null; r.Delete(); Pump(); } // לחיצה כפולה בטעות
                else if (Live != null && Live.Id == r.Id) PumpLive();
                else if (Set.RecordOnly) r.Only = true;
                else Enqueue(r, Set.Language);
            }
            Raise();
        }

        public void Notify(string title, string text, bool bad)
        {
            tray.ShowBalloonTip(6000, title, text, bad ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        public void ShowWindow()
        {
            if (win == null) win = new MainForm(this);
            win.Reveal();
        }

        // ---- תור תמלול: אחד אחרי השני, ברקע ----
        public void Enqueue(Rec r, string lang)
        {
            foreach (var q in queue) if (q.Key.Id == r.Id) return;
            if (BusyId == r.Id) return;
            Failed.Remove(r.Id); r.Only = false;
            queue.AddLast(new KeyValuePair<Rec, string>(r, lang));
            Pump(); Raise();
        }
        public void SetRecordOnly(bool v)
        {
            Set.RecordOnly = v; Set.Save();
            if (v)
            {
                foreach (var q in queue) q.Key.Only = true; queue.Clear();
                if (Live != null) { if (!Mic.Active) Live.Only = true; Live = null; }
            }
            Raise();
        }
        public bool Waiting(string id) { foreach (var q in queue) if (q.Key.Id == id) return true; return false; }
        public bool AnyWaitingFor(Model m) { foreach (var q in queue) if (Model.For(q.Value) == m && !m.Ready) return true; return false; }
        public void Forget(string id)
        {
            for (var n = queue.First; n != null; n = n.Next) if (n.Value.Key.Id == id) { queue.Remove(n); return; }
        }
        void Pump()
        {
            if (worker || liveBusy || Live != null || exiting || SetupError != "") return;
            LinkedListNode<KeyValuePair<Rec, string>> n = queue.First;
            while (n != null && !Model.For(n.Value.Value).Ready) n = n.Next; // ממתין להורדת המודל
            if (n == null) return;
            queue.Remove(n); worker = true;
            var rec = n.Value.Key; var model = Model.For(n.Value.Value);
            BusyId = rec.Id; Busy = "מתמלל שיחה מ-" + rec.When.ToString("dd/MM HH:mm"); BusyPercent = 0;
            new Thread(() =>
            {
                string err = null, text = null;
                try { text = Engine.Transcribe(rec, model, p => Post(() => { if (BusyId == rec.Id) { BusyPercent = p; Raise(); } })); }
                catch (Exception e) { err = e.Message; }
                Post(() =>
                {
                    worker = false; BusyId = null; Busy = ""; BusyPercent = -1;
                    if (err != null) { Failed[rec.Id] = err; if (!exiting) Notify("התמלול לא הצליח", "אפשר לנסות שוב מתוך חלון השיחות.", true); }
                    else Saved(rec, text);
                    Raise(); PumpLive(); Pump();
                });
            }) { IsBackground = true }.Start();
        }

        public void Send(Rec r, string to, Action<string> done)
        {
            var s = Set; mailing++;
            new Thread(() =>
            {
                string err = null;
                try { Mailer.Gmail(r, s, to); }
                catch (SmtpException e)
                {
                    err = e.StatusCode == SmtpStatusCode.MustIssueStartTlsFirst || e.Message.Contains("5.7")
                        ? "Gmail לא קיבל את הסיסמה. בהגדרות צריך סיסמת אפליקציה (16 אותיות), לא הסיסמה הרגילה."
                        : "המייל לא נשלח: " + e.Message + (e.InnerException != null ? " " + e.InnerException.Message : "");
                }
                catch (Exception e) { err = "המייל לא נשלח: " + e.Message; }
                Post(() => { mailing--; if (done != null) done(err); else if (err != null) Notify("המייל לא נשלח", err, true); });
            }) { IsBackground = true }.Start();
        }

        public void Download(Model m)
        {
            if (downloading) return;
            downloading = true; Fetching = m; SetupStatus = "מתחבר..."; SetupPercent = 0; Raise();
            new Thread(() =>
            {
                string err = null;
                try { m.Download((p, t) => Post(() => { SetupPercent = p; SetupStatus = t; Raise(); })); }
                catch (Exception e) { err = e.Message; }
                Post(() =>
                {
                    downloading = false; SetupStatus = err ?? "";
                    if (err == null) Notify("מוכן", m.Title + " מוכן לשימוש.", false);
                    Raise(); Pump();
                });
            }) { IsBackground = true }.Start();
        }
        public Model Fetching;
        public string SetupStatus = ""; public int SetupPercent;

        void Quit()
        {
            if (Mic.Active && MessageBox.Show("יש הקלטה פעילה. לעצור, לשמור ולצאת?", "קשב", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1, Ui.Rtl) != DialogResult.Yes) return;
            exiting = true; Mic.StopAndWait(); if (win != null) win.SaveEdits();
            Engine.KillRunning(); UnbindKeys(); tray.Visible = false;
            Application.Exit();
        }
    }

    static class Player
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int mciSendStringW(string cmd, StringBuilder ret, int len, IntPtr cb);
        public static string Playing;
        public static bool Play(Rec r)
        {
            Stop();
            if (mciSendStringW("open \"" + r.Wav + "\" type waveaudio alias keshev", null, 0, IntPtr.Zero) != 0) return false;
            if (mciSendStringW("play keshev", null, 0, IntPtr.Zero) != 0) { Stop(); return false; }
            Playing = r.Id; return true;
        }
        public static void Stop() { mciSendStringW("close keshev", null, 0, IntPtr.Zero); Playing = null; }
        public static bool Ended()
        {
            var sb = new StringBuilder(64); mciSendStringW("status keshev mode", sb, 64, IntPtr.Zero);
            return sb.ToString() != "playing";
        }
    }

    // ---------- עיצוב ----------
    static class Ui
    {
        public static readonly Color Teal = Color.FromArgb(0, 121, 140), Deep = Color.FromArgb(0, 78, 100), Coral = Color.FromArgb(232, 72, 85),
            Sun = Color.FromArgb(255, 200, 60), Ink = Color.FromArgb(22, 45, 56), Pale = Color.FromArgb(232, 246, 248), Mint = Color.FromArgb(30, 150, 100),
            Violet = Color.FromArgb(112, 72, 190), Soft = Color.FromArgb(90, 115, 125);
        public const MessageBoxOptions Rtl = MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign;
        static float dpi;
        public static int S(int px)
        {
            if (dpi == 0) using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX;
            return (int)Math.Round(px * dpi / 96f);
        }
        public static Font F(float pt, bool bold) { return new Font("Segoe UI", pt, bold ? FontStyle.Bold : FontStyle.Regular); }
        public static void Error(IWin32Window w, string t) { MessageBox.Show(w, t, "קשב", MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, Rtl); }
        public static void Info(IWin32Window w, string t) { MessageBox.Show(w, t, "קשב", MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, Rtl); }
        public static string KeyName(int mods, int key)
        {
            var k = (Keys)key; var n = k >= Keys.D0 && k <= Keys.D9 ? ((int)(k - Keys.D0)).ToString() : k.ToString();
            return ((mods & 2) != 0 ? "Ctrl+" : "") + ((mods & 1) != 0 ? "Alt+" : "") + ((mods & 4) != 0 ? "Shift+" : "") + n;
        }
        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
        public static bool OpenUrl(string u)
        {
            try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); return true; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }
        public static bool Copy(string t)
        {
            try { Clipboard.SetDataObject(t, true, 5, 100); return true; } catch (ExternalException) { return false; }
        }
        public const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.RightToLeft | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        public const TextFormatFlags RightText = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.RightToLeft | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
    }

    class Pill : Button
    {
        public Color Fill; bool over;
        public Pill(string text, Color fill, int width, EventHandler click)
        {
            Text = text; Fill = fill; ForeColor = Color.White; Font = Ui.F(10, true); Cursor = Cursors.Hand;
            Size = new Size(Ui.S(width), Ui.S(38)); Margin = new Padding(Ui.S(3)); Click += click;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { over = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            Color back = Parent is Header ? Ui.Teal : Parent.BackColor;
            g.Clear(back);
            if (Parent is Header) ((Header)Parent).PaintBehind(g, this);
            var c = !Enabled ? Color.FromArgb(178, 196, 202) : over ? ControlPaint.Light(Fill, 0.25f) : Fill;
            using (var p = Ui.Round(new RectangleF(1, 1, Width - 3, Height - 3), Ui.S(10)))
            using (var b = new SolidBrush(c))
            {
                g.FillPath(b, p);
                if (Focused && ShowFocusCues) using (var pen = new Pen(Ui.Ink, 2)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor, Ui.Center);
        }
    }

    class Header : Panel
    {
        public string Sub = ""; public bool Live; public int Level;
        public Header() { DoubleBuffered = true; ResizeRedraw = true; }
        public void PaintBehind(Graphics g, Control c)
        {
            using (var b = new LinearGradientBrush(new Rectangle(-c.Left, -c.Top, Math.Max(1, Width), Math.Max(1, Height)), Ui.Deep, Ui.Teal, 0f)) g.FillRectangle(b, 0, 0, c.Width, c.Height);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Width < 1 || Height < 1) return;
            using (var b = new LinearGradientBrush(ClientRectangle, Ui.Deep, Ui.Teal, 0f)) e.Graphics.FillRectangle(b, ClientRectangle);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            int m = Ui.S(18), ic = Ui.S(56);
            Art.Logo(g, new RectangleF(Width - m - ic, (Height - ic) / 2, ic, ic), Live);
            int right = Width - m - ic - Ui.S(12);
            using (var f = Ui.F(20, true)) TextRenderer.DrawText(g, "קשב", f, new Rectangle(right - Ui.S(300), Ui.S(8), Ui.S(300), Ui.S(42)), Color.White, Ui.RightText);
            using (var f = Ui.F(11, false)) TextRenderer.DrawText(g, Sub, f, new Rectangle(right - Ui.S(420), Ui.S(50), Ui.S(420), Ui.S(26)), Live ? Ui.Sun : Color.FromArgb(215, 240, 244), Ui.RightText);
            if (!Live) return;
            // מד עוצמה: רואים שהמיקרופון שומע
            int bars = 12, lit = (int)Math.Min(bars, Math.Sqrt(Level / 32768.0) * 1.6 * bars), bw = Ui.S(6), x0 = Ui.S(250);
            for (int i = 0; i < bars; i++)
            {
                int h = Ui.S(8 + i * 3);
                using (var b = new SolidBrush(i < lit ? Ui.Sun : Color.FromArgb(70, 255, 255, 255)))
                    g.FillRectangle(b, x0 + i * (bw + Ui.S(3)), Height / 2 + Ui.S(20) - h, bw, h);
            }
        }
    }

    static class Art
    {
        public static void Logo(Graphics g, RectangleF r, bool live)
        {
            var st = g.Save(); g.SmoothingMode = SmoothingMode.AntiAlias; g.TranslateTransform(r.X, r.Y); g.ScaleTransform(r.Width / 64f, r.Height / 64f);
            using (var p = Ui.Round(new RectangleF(1, 1, 62, 62), 17)) using (var b = new SolidBrush(live ? Ui.Coral : Ui.Sun)) g.FillPath(b, p);
            var c = live ? Color.White : Ui.Deep;
            using (var b = new SolidBrush(c)) using (var p = Ui.Round(new RectangleF(24, 11, 16, 27), 7.9f)) g.FillPath(b, p);
            using (var pen = new Pen(c, 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            { g.DrawArc(pen, 16, 17, 32, 28, 10, 160); g.DrawLine(pen, 32, 45, 32, 53); g.DrawLine(pen, 24, 53, 40, 53); }
            g.Restore(st);
        }
        public static Icon TrayIcon(bool live) { return Make(32, live); }
        public static Icon Make(int size, bool live)
        {
            using (var bmp = new Bitmap(size, size)) { using (var g = Graphics.FromImage(bmp)) Logo(g, new RectangleF(0, 0, size, size), live); return Icon.FromHandle(bmp.GetHicon()); }
        }
    }

    // ---------- החלון הראשי ----------
    class MainForm : Form
    {
        readonly Hub hub;
        readonly Header head = new Header();
        readonly Panel setup = new Panel(), pane = new Panel();
        readonly Label setupText = new Label(), empty = new Label(), info = new Label(), nameLabel = new Label();
        readonly ProgressBar setupBar = new ProgressBar();
        readonly ListBox list = new ListBox();
        readonly TextBox text = new TextBox(), name = new TextBox();
        readonly Pill btnRec, btnSetup, btnPlay, btnAgain, btnClaude, btnMail, btnCopy, btnDelete;
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 200 };
        readonly System.Windows.Forms.Timer saver = new System.Windows.Forms.Timer { Interval = 800 };
        string shown; bool loading, dirtyText, dirtyName; string listKey = "";
        Model wanted;

        public MainForm(Hub h)
        {
            hub = h;
            Text = "קשב - השיחות שלי"; Icon = Art.Make(32, false); BackColor = Color.White; Font = Ui.F(10, false);
            RightToLeft = RightToLeft.Yes; StartPosition = FormStartPosition.CenterScreen; KeyPreview = true;
            ClientSize = new Size(Ui.S(1000), Ui.S(620)); MinimumSize = new Size(Ui.S(900), Ui.S(500));

            head.Dock = DockStyle.Top; head.Height = Ui.S(86);
            btnRec = new Pill("התחל הקלטה", Ui.Coral, 210, (s, e) => hub.Toggle()) { Font = Ui.F(12, true) };
            btnRec.SetBounds(Ui.S(18), Ui.S(18), Ui.S(210), Ui.S(50)); head.Controls.Add(btnRec);

            setup.Size = new Size(Ui.S(1000), Ui.S(64)); setup.Dock = DockStyle.Top; setup.BackColor = Color.FromArgb(255, 243, 205); setup.Visible = false;
            btnSetup = new Pill("הורד עכשיו", Ui.Mint, 140, (s, e) => { if (wanted != null) hub.Download(wanted); });
            btnSetup.Location = new Point(Ui.S(18), Ui.S(13)); setup.Controls.Add(btnSetup);
            setupText.SetBounds(Ui.S(175), Ui.S(6), Ui.S(805), Ui.S(30)); setupText.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; setupText.TextAlign = ContentAlignment.MiddleLeft;
            setupText.Font = Ui.F(10.5f, true); setupText.ForeColor = Ui.Ink; setup.Controls.Add(setupText);
            setupBar.SetBounds(Ui.S(175), Ui.S(40), Ui.S(805), Ui.S(12)); setupBar.Anchor = setupText.Anchor; setup.Controls.Add(setupBar);

            var side = new Panel { Dock = DockStyle.Right, Width = Ui.S(270), BackColor = Ui.Pale, Padding = new Padding(Ui.S(8)) };
            list.Dock = DockStyle.Fill; list.BorderStyle = BorderStyle.None; list.BackColor = Ui.Pale; list.DrawMode = DrawMode.OwnerDrawFixed; list.ItemHeight = Ui.S(62); list.IntegralHeight = false;
            list.DrawItem += DrawRow; list.SelectedIndexChanged += (s, e) => { if (!loading) ShowSelected(); };
            var foot = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = Ui.S(46), BackColor = Ui.Pale };
            foot.Controls.Add(new Pill("הגדרות", Ui.Deep, 105, (s, e) => OpenSettings()));
            foot.Controls.Add(new Pill("תיקיית הקבצים", Ui.Soft, 135, (s, e) => Ui.OpenUrl(Paths.Recordings)));
            var only = new CheckBox { Text = "הקלטה בלבד, בלי תמלול", Checked = hub.Set.RecordOnly, Dock = DockStyle.Bottom, Height = Ui.S(34), Font = Ui.F(10.5f, true), ForeColor = Ui.Ink, BackColor = Ui.Pale, Padding = new Padding(0, 0, Ui.S(6), 0) };
            only.CheckedChanged += (s, e) => hub.SetRecordOnly(only.Checked);
            side.Controls.Add(list); side.Controls.Add(only); side.Controls.Add(foot);

            pane.Dock = DockStyle.Fill; pane.BackColor = Color.White; pane.Padding = new Padding(Ui.S(14), Ui.S(8), Ui.S(14), Ui.S(10));
            var top = new Panel { Dock = DockStyle.Top, Height = Ui.S(42), BackColor = Color.White };
            nameLabel.Text = "עם מי דיברתי:"; nameLabel.Dock = DockStyle.Right; nameLabel.Width = Ui.S(120); nameLabel.TextAlign = ContentAlignment.MiddleLeft; nameLabel.Font = Ui.F(10.5f, true); nameLabel.ForeColor = Ui.Ink;
            var nameHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, Ui.S(6), 0, 0) };
            name.Dock = DockStyle.Top; name.Font = Ui.F(12, false); name.TextChanged += (s, e) => { if (!loading) { dirtyName = true; Later(); } };
            nameHost.Controls.Add(name); top.Controls.Add(nameHost); top.Controls.Add(nameLabel);
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(46), BackColor = Color.White, WrapContents = false };
            btnClaude = new Pill("נתח עם Claude", Ui.Violet, 130, (s, e) => Analyze());
            btnMail = new Pill("שלח במייל", Ui.Teal, 108, (s, e) => Mail());
            btnPlay = new Pill("השמע", Ui.Mint, 84, (s, e) => PlayOrStop());
            btnCopy = new Pill("העתק", Ui.Deep, 78, (s, e) => { var r = Sel; SaveEdits(); if (r != null && Ui.Copy(Mailer.FullText(r))) info.Text = "הטקסט הועתק."; });
            btnAgain = new Pill("תמלל שוב", Ui.Soft, 92, (s, e) => Again());
            btnDelete = new Pill("נקה", Ui.Coral, 72, (s, e) => ClearMenu());
            bar.Controls.AddRange(new Control[] { btnClaude, btnMail, btnPlay, btnCopy, btnAgain, btnDelete });
            info.Dock = DockStyle.Bottom; info.Height = Ui.S(28); info.ForeColor = Ui.Soft; info.TextAlign = ContentAlignment.MiddleLeft;
            text.Multiline = true; text.Dock = DockStyle.Fill; text.ScrollBars = ScrollBars.Vertical; text.Font = Ui.F(12.5f, false); text.BorderStyle = BorderStyle.FixedSingle; text.ForeColor = Ui.Ink; text.BackColor = Color.White;
            text.MaxLength = 0; text.TextChanged += (s, e) => { if (!loading) { dirtyText = true; Later(); } };
            pane.Controls.Add(text); pane.Controls.Add(info); pane.Controls.Add(bar); pane.Controls.Add(top);
            empty.Dock = DockStyle.Fill; empty.TextAlign = ContentAlignment.MiddleCenter; empty.Font = Ui.F(14, false); empty.ForeColor = Ui.Soft; empty.BackColor = Color.White;

            Controls.Add(pane); Controls.Add(empty); Controls.Add(side); Controls.Add(setup); Controls.Add(head);
            hub.Changed += () => { if (Visible) RefreshAll(); };
            tick.Tick += (s, e) => { if (hub.Mic.Active) { head.Level = hub.Mic.Level; HeadText(); } if (Player.Playing != null && Player.Ended()) { Player.Stop(); Buttons(); } };
            saver.Tick += (s, e) => SaveEdits();
        }

        Rec Sel { get { return list.SelectedItem as Rec; } }
        void Later() { saver.Stop(); saver.Start(); }

        public void Reveal()
        {
            RefreshAll();
            if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
            Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate(); tick.Start(); RefreshAll();
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveEdits(); Player.Stop();
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; tick.Stop(); Hide(); } // ממשיך לעבוד ברקע
            base.OnFormClosing(e);
        }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); base.OnKeyDown(e); }

        void HeadText()
        {
            head.Live = hub.Mic.Active;
            head.Sub = hub.Mic.Active ? (hub.Live != null ? "מקליט ומתמלל  " : "מקליט עכשיו  ") + Rec.Clock(DateTime.Now - hub.Mic.Started)
                : hub.Busy != "" ? hub.Busy + "  " + Math.Max(0, hub.BusyPercent) + "%"
                : "מוכן. להתחלה ולעצירה: " + Ui.KeyName(hub.Set.RecMods, hub.Set.RecKey);
            btnRec.Text = hub.Mic.Active ? "עצור הקלטה" : "התחל הקלטה";
            btnRec.Fill = hub.Mic.Active ? Ui.Mint : Ui.Coral;
            head.Invalidate(true);
        }

        void RefreshAll()
        {
            HeadText();
            // פס הכנה
            wanted = null;
            var need = Model.For(hub.Set.Language);
            if (hub.Downloading) wanted = hub.Fetching;
            else if (!hub.Set.RecordOnly && !need.Ready) wanted = need;
            else if (hub.AnyWaitingFor(Model.Hebrew)) wanted = Model.Hebrew;
            else if (hub.AnyWaitingFor(Model.Any)) wanted = Model.Any;
            setup.Visible = wanted != null || hub.SetupError != "";
            if (hub.SetupError != "") { setupText.Text = hub.SetupError; btnSetup.Visible = setupBar.Visible = false; }
            else if (wanted != null)
            {
                btnSetup.Enabled = !hub.Downloading; setupBar.Visible = hub.Downloading; btnSetup.Text = hub.Downloading ? "מוריד..." : hub.SetupStatus != "" ? "נסה שוב" : "הורד עכשיו";
                setupText.Text = hub.SetupStatus != "" ? hub.SetupStatus
                    : wanted == Model.Hebrew ? "צעד אחרון: הורדת מנוע התמלול בעברית (1.6 ג'יגה, פעם אחת בלבד)." : "לתמלול בשפות אחרות צריך הורדה נוספת (0.8 ג'יגה, פעם אחת בלבד).";
                setupBar.Value = Math.Max(0, Math.Min(100, hub.SetupPercent));
            }
            // רשימה
            var all = Rec.All();
            if (hub.Mic.Active && hub.Mic.Current != null && hub.Live == null) all.RemoveAll(r => r.Id == hub.Mic.Current.Id);
            var key = string.Join("|", all.ConvertAll(r => r.Id));
            if (key != listKey)
            {
                var keep = shown; bool grew = listKey != "" && all.Count > list.Items.Count;
                listKey = key; loading = true; list.BeginUpdate(); list.Items.Clear();
                foreach (var r in all) list.Items.Add(r);
                int idx = grew && !dirtyText && !dirtyName ? 0 : all.FindIndex(r => r.Id == keep);
                if (idx < 0 && all.Count > 0) idx = 0;
                if (all.Count > 0) list.SelectedIndex = idx;
                list.EndUpdate(); loading = false; ShowSelected();
            }
            else list.Invalidate();
            empty.Text = "עדיין אין שיחות.\n\nלחץ " + Ui.KeyName(hub.Set.RecMods, hub.Set.RecKey) + " כדי להתחיל להקליט,\nולחץ שוב כדי לעצור.";
            ShowLive();
            pane.Visible = all.Count > 0; empty.Visible = all.Count == 0;
            Buttons();
        }

        bool IsLive(Rec r) { return r != null && hub.Live != null && hub.Live.Id == r.Id; }
        void ShowLive()
        {
            if (!IsLive(Sel)) return;
            var t = hub.LiveText == "" ? "מקשיב... הטקסט יופיע כאן תוך כדי השיחה." : hub.LiveText;
            if (text.Text == t) return;
            loading = true; text.Text = t; text.Select(t.Length, 0); text.ScrollToCaret(); loading = false;
        }
        string Status(Rec r)
        {
            string err;
            if (IsLive(r)) return hub.Mic.Active ? "מקליט ומתמלל" : "מסיים תמלול";
            if (hub.BusyId == r.Id) return "מתמלל... " + Math.Max(0, hub.BusyPercent) + "%";
            if (hub.Waiting(r.Id)) return "ממתין לתמלול";
            if (hub.Failed.TryGetValue(r.Id, out err)) return "התמלול נכשל";
            return r.HasText ? "תומלל" : r.Only ? "הקלטה בלבד" : "לא תומלל";
        }
        void DrawRow(object s, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var r = (Rec)list.Items[e.Index]; bool sel = (e.State & DrawItemState.Selected) != 0; var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Ui.Pale)) g.FillRectangle(b, e.Bounds);
            var box = new RectangleF(e.Bounds.X + 2, e.Bounds.Y + 3, e.Bounds.Width - 5, e.Bounds.Height - 7);
            using (var p = Ui.Round(box, Ui.S(9))) using (var b = new SolidBrush(sel ? Ui.Teal : Color.White)) g.FillPath(b, p);
            var ink = sel ? Color.White : Ui.Ink; var soft = sel ? Color.FromArgb(215, 240, 244) : Ui.Soft;
            int x = e.Bounds.X + Ui.S(10), w = e.Bounds.Width - Ui.S(22), y = e.Bounds.Y + Ui.S(6);
            var nm = r.Name == "" ? "שיחה " + r.When.ToString("dd/MM HH:mm") : r.Name;
            using (var f = Ui.F(11, true)) TextRenderer.DrawText(g, nm, f, new Rectangle(x, y, w, Ui.S(25)), ink, Ui.RightText);
            var st = Status(r);
            using (var f = Ui.F(9, false))
            {
                TextRenderer.DrawText(g, r.When.ToString("dd/MM/yyyy HH:mm") + "   " + Rec.Clock(r.Length), f, new Rectangle(x + w / 3, y + Ui.S(25), w - w / 3, Ui.S(22)), soft, Ui.RightText);
                TextRenderer.DrawText(g, st, f, new Rectangle(x, y + Ui.S(25), w / 2, Ui.S(22)), sel ? Ui.Sun : st == "תומלל" ? Ui.Mint : st == "התמלול נכשל" ? Ui.Coral : Ui.Violet, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.RightToLeft | TextFormatFlags.SingleLine);
            }
        }

        void ShowSelected()
        {
            var r = Sel;
            if (r != null && r.Id == shown) { Buttons(); return; }
            SaveEdits(); Player.Stop();
            Fill(r); ShowLive(); list.Invalidate();
        }
        void Fill(Rec r)
        {
            loading = true; shown = r == null ? null : r.Id;
            name.Text = r == null ? "" : r.Name; text.Text = r == null ? "" : r.Text; text.Select(0, 0);
            loading = false; dirtyText = dirtyName = false; info.Text = ""; Buttons();
        }
        public void TextArrived(string id) { if (id == shown) { SaveEdits(true); var r = Sel; if (r != null) Fill(r); } }
        public void SaveEdits() { SaveEdits(false); }
        void SaveEdits(bool nameOnly)
        {
            saver.Stop();
            if (shown == null) return;
            var r = new Rec { Id = shown };
            if (File.Exists(r.Wav))
            {
                if (dirtyName) { r.Name = name.Text.Trim(); list.Invalidate(); }
                if (dirtyText && !nameOnly && r.HasText) r.Text = text.Text;
            }
            dirtyName = dirtyText = false;
        }
        void Buttons()
        {
            var r = Sel; bool live = IsLive(r), has = r != null && r.HasText, busy = live || r != null && (hub.BusyId == r.Id || hub.Waiting(r.Id));
            btnPlay.Enabled = r != null && !hub.Mic.Active; btnPlay.Text = Player.Playing != null ? "עצור" : "השמע"; btnPlay.Invalidate();
            btnClaude.Enabled = btnCopy.Enabled = has; btnMail.Enabled = r != null && !sending && !live; btnAgain.Text = has ? "תמלל שוב" : "תמלל"; btnAgain.Invalidate(); btnAgain.Enabled = r != null && !busy; btnDelete.Enabled = r != null;
            text.ReadOnly = !has || busy;
            string err;
            if (r != null && !has && info.Text == "") info.Text = "";
            if (r != null && hub.Failed.TryGetValue(r.Id, out err)) info.Text = err.Replace("\r\n", " ");
            else if (busy && !has) info.Text = live ? "התמלול רץ תוך כדי השיחה." : hub.BusyId == r.Id ? "מתמלל עכשיו. אפשר להמשיך לעבוד כרגיל." : "התמלול יתחיל לבד כשיגיע התור.";
            else if (r != null && !has && r.Only) { if (info.Text == "" || info.Text.StartsWith("התמלול")) info.Text = "הקלטה בלבד. אם תרצה תמלול, לחץ על תמלל."; }
            else if (info.Text.StartsWith("הקלטה בלבד") || info.Text.StartsWith("מתמלל") || info.Text.StartsWith("התמלול")) info.Text = "";
        }

        void PlayOrStop()
        {
            if (Player.Playing != null) Player.Stop();
            else if (Sel != null && !Player.Play(Sel)) Ui.Error(this, "לא ניתן להשמיע. בדוק שהרמקולים מחוברים.");
            Buttons();
        }
        void Again()
        {
            var r = Sel; if (r == null) return; SaveEdits();
            var m = new ContextMenuStrip { RightToLeft = RightToLeft.Yes, Font = Ui.F(11, false) };
            Action<string> go = lang =>
            {
                if (r.HasText && MessageBox.Show(this, "התמלול הקיים, כולל תיקונים שעשית, יוחלף בחדש. להמשיך?", "קשב", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, Ui.Rtl) != DialogResult.Yes) return;
                hub.Enqueue(r, lang);
            };
            m.Items.Add("בעברית", null, (s, e) => go("he"));
            m.Items.Add("בשפה אחרת (זיהוי אוטומטי)", null, (s, e) => go("auto"));
            m.Show(btnAgain, new Point(0, btnAgain.Height));
        }
        void ClearMenu()
        {
            var r = Sel; if (r == null) return;
            var others = Rec.All(); others.RemoveAll(IsLive);
            if (hub.Mic.Active && hub.Mic.Current != null) others.RemoveAll(x => x.Id == hub.Mic.Current.Id);
            var m = new ContextMenuStrip { RightToLeft = RightToLeft.Yes, Font = Ui.F(11, false) };
            var one = m.Items.Add("נקה רק את השיחה הזאת", null, (s, e) => Remove()); one.Enabled = !IsLive(r) && hub.BusyId != r.Id;
            var all = m.Items.Add("נקה את כל השיחות (" + others.Count + ")", null, (s, e) => RemoveAll(others)); all.Enabled = others.Count > 0;
            m.Show(btnDelete, new Point(0, btnDelete.Height));
        }
        void RemoveAll(List<Rec> l)
        {
            if (MessageBox.Show(this, "למחוק את כל " + l.Count + " השיחות?\nכל ההקלטות והתמלולים במחשב הזה יימחקו לתמיד, ולא יהיה אפשר לשחזר אותם.", "קשב", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, Ui.Rtl) != DialogResult.Yes) return;
            Player.Stop(); dirtyName = dirtyText = false; saver.Stop(); shown = null; int bad = 0;
            foreach (var r in l) { hub.Forget(r.Id); hub.Failed.Remove(r.Id); try { r.Delete(); } catch (IOException) { bad++; } catch (UnauthorizedAccessException) { bad++; } }
            RefreshAll();
            if (bad > 0) Ui.Error(this, bad + " שיחות לא נמחקו כי הקובץ בשימוש. נסה שוב בעוד רגע.");
        }
        void Remove()
        {
            var r = Sel; if (r == null) return;
            if (MessageBox.Show(this, "למחוק את " + (r.Name == "" ? "השיחה מ-" + r.When.ToString("dd/MM HH:mm") : r.Name) + "?\nההקלטה והתמלול יימחקו לתמיד.", "קשב", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2, Ui.Rtl) != DialogResult.Yes) return;
            Player.Stop(); dirtyName = dirtyText = false; saver.Stop();
            hub.Forget(r.Id); hub.Failed.Remove(r.Id); shown = null;
            try { r.Delete(); } catch (IOException e) { Ui.Error(this, "לא ניתן למחוק: " + e.Message); }
            RefreshAll();
        }

        void Analyze()
        {
            var r = Sel; if (r == null) return; SaveEdits();
            var p = "לפניך תמלול אוטומטי של שיחה שהייתה לי במשרד. לא הבנתי את כל מה שנאמר, וייתכן שיש טעויות תמלול.\r\n" +
                "ענה בעברית פשוטה וקצרה:\r\n1. על מה הייתה השיחה, בשתי שורות\r\n2. מה האדם ביקש ממני או רצה\r\n3. מה סוכם, כולל תאריכים, כמויות, שמות ומספרים\r\n" +
                "4. מה אני צריך לעשות עכשיו\r\n5. מה לא ברור בתמלול ומה כדאי לברר איתו. אל תנחש: ציין מה לא בטוח.\r\n" +
                "אם יש חלקים בשפה אחרת, תרגם אותם לעברית.\r\n\r\n--- תחילת התמלול ---\r\n" + Mailer.FullText(r) + "\r\n--- סוף התמלול ---";
            if (!Ui.Copy(p)) { Ui.Error(this, "לא ניתן להעתיק כרגע. נסה שוב."); return; }
            if (!Ui.OpenUrl("https://claude.ai/new")) { Ui.Error(this, "לא ניתן לפתוח את הדפדפן."); return; }
            info.Text = "נפתח Claude. לחץ שם Ctrl+V ואז Enter.";
        }

        bool sending;
        void Mail()
        {
            var r = Sel; if (r == null) return; SaveEdits();
            var to = Prompt.Ask(this, "לאיזו כתובת לשלוח?", hub.Set.MailTo);
            if (to == null) return;
            if (hub.Set.GmailReady)
            {
                sending = true; Buttons(); info.Text = "שולח...";
                hub.Send(r, to, err =>
                {
                    sending = false; Buttons(); info.Text = err == null ? "המייל נשלח אל " + to : "";
                    if (err != null) Ui.Error(this, err);
                });
                return;
            }
            Cursor = Cursors.WaitCursor; bool ok;
            try { ok = Mailer.Outlook(r, hub.Set, to); } finally { Cursor = Cursors.Default; }
            if (ok) { info.Text = "נפתחה טיוטה ב-Outlook. לחץ שם על שלח."; return; }
            if (r.HasText) Ui.Copy(Mailer.FullText(r)); else Process.Start("explorer.exe", "/select,\"" + r.Wav + "\"");
            Ui.OpenUrl("mailto:" + to + "?subject=" + Uri.EscapeDataString(Mailer.Subject(r)));
            info.Text = r.HasText ? "נפתח מייל חדש. לחץ בתוכו Ctrl+V כדי להדביק את התמלול." : "נפתח מייל חדש. גרור אליו את קובץ ההקלטה המסומן.";
        }
        public void OpenSettings()
        {
            hub.UnbindKeys();
            using (var d = new SettingsForm(hub.Set)) d.ShowDialog(this);
            hub.Install();
            var bad = hub.BindKeys(); RefreshAll();
            if (bad != "") Ui.Error(this, bad + "\nבחר קיצור אחר.");
        }
    }

    static class Prompt
    {
        public static bool Valid(string a) { try { return new MailAddress(a).Address == a && a.LastIndexOf('.') > a.IndexOf('@'); } catch (FormatException) { return false; } catch (ArgumentException) { return false; } }
        public static string Ask(IWin32Window w, string q, string def)
        {
            using (var f = new Form { Text = "קשב", RightToLeft = RightToLeft.Yes, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, BackColor = Color.White, ClientSize = new Size(Ui.S(420), Ui.S(150)) })
            {
                var l = new Label { Text = q, Font = Ui.F(12, true), ForeColor = Ui.Ink, TextAlign = ContentAlignment.MiddleLeft }; l.SetBounds(Ui.S(20), Ui.S(12), Ui.S(380), Ui.S(30));
                var t = new TextBox { Text = def, Font = Ui.F(12, false), RightToLeft = RightToLeft.No }; t.SetBounds(Ui.S(20), Ui.S(48), Ui.S(380), Ui.S(30));
                string res = null;
                var ok = new Pill("שלח", Ui.Teal, 120, (s, e) => { if (Valid(t.Text.Trim())) { res = t.Text.Trim(); f.Close(); } else { l.Text = "הכתובת לא תקינה, נסה שוב"; l.ForeColor = Ui.Coral; } }); ok.Location = new Point(Ui.S(280), Ui.S(96));
                var no = new Pill("ביטול", Ui.Soft, 100, (s, e) => f.Close()); no.Location = new Point(Ui.S(20), Ui.S(96));
                f.Controls.AddRange(new Control[] { t, ok, no, l }); f.AcceptButton = ok; f.CancelButton = no;
                f.ShowDialog(w); return res;
            }
        }
    }

    // ---------- הגדרות ----------
    class SettingsForm : Form
    {
        int y = 14; readonly Settings s;
        const int W = 560;
        public SettingsForm(Settings set)
        {
            s = set; Text = "קשב - הגדרות"; RightToLeft = RightToLeft.Yes; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent; BackColor = Color.White; Font = Ui.F(10.5f, false); ForeColor = Ui.Ink; AutoScroll = true;
            Title("קיצורי מקשים (לחץ על התיבה ואז על המקשים)");
            var k1 = new KeyBox(s.RecMods, s.RecKey); Row("התחלה ועצירה של הקלטה", k1);
            var k2 = new KeyBox(s.OpenMods, s.OpenKey); Row("פתיחת חלון השיחות", k2);
            Title("הקלטה ותמלול");
            var lang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; lang.Items.AddRange(new object[] { "עברית", "שפה אחרת (זיהוי אוטומטי)" }); lang.SelectedIndex = s.Language == "auto" ? 1 : 0; Row("שפת השיחות", lang);
            var max = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList }; var mins = new[] { 15, 30, 60, 120, 180 };
            foreach (var m in mins) max.Items.Add(m + " דקות"); max.SelectedIndex = Math.Max(0, Array.IndexOf(mins, s.MaxMinutes)); Row("עצירה אוטומטית אם שכחתי", max);
            var auto = Check("הפעל לבד כשהמחשב נדלק", s.StartWithWindows);
            var upd = Check("עדכן את קשב לבד (גרסה " + Updater.Mine.ToString(2) + ")", s.AutoUpdate);
            Title("מייל");
            var to = Row("שלח תמיד אל", new TextBox { Text = s.MailTo, RightToLeft = RightToLeft.No });
            var attach = Check("צרף גם את קובץ הקול", s.AttachAudio);
            var gu = Row("ה-Gmail שלי", new TextBox { Text = s.GmailUser, RightToLeft = RightToLeft.No });
            var gp = Row("סיסמת אפליקציה של Gmail", new TextBox { Text = s.GmailPass, RightToLeft = RightToLeft.No, UseSystemPasswordChar = true });
            var link = new LinkLabel { Text = "איפה משיגים סיסמת אפליקציה? לחץ כאן", LinkColor = Ui.Teal, TextAlign = ContentAlignment.MiddleLeft }; Put(link, 28);
            link.LinkClicked += (a, b) => Ui.OpenUrl("https://myaccount.google.com/apppasswords");
            var am = Check("שלח מייל לבד בסוף כל תמלול", s.AutoMail);
            Put(new Label { Text = "בלי Gmail, הכפתור \"שלח במייל\" יפתח טיוטה ב-Outlook.", ForeColor = Ui.Soft, TextAlign = ContentAlignment.MiddleLeft }, 26);
            y += 8;
            var ok = new Pill("שמור", Ui.Mint, 130, (a, b) =>
            {
                string mt = to.Text.Trim(), g = gu.Text.Trim(), p = gp.Text.Replace(" ", "");
                if (mt != "" && !Prompt.Valid(mt) || g != "" && !Prompt.Valid(g)) { Ui.Error(this, "אחת מכתובות המייל לא תקינה."); return; }
                if (k1.Mods == k2.Mods && k1.Key == k2.Key) { Ui.Error(this, "שני הקיצורים זהים. בחר קיצור שונה לכל פעולה."); return; }
                if (am.Checked && (mt == "" || g == "" || p == "")) { Ui.Error(this, "לשליחה אוטומטית צריך למלא כתובת לשליחה, Gmail וסיסמת אפליקציה."); return; }
                s.RecMods = k1.Mods; s.RecKey = k1.Key; s.OpenMods = k2.Mods; s.OpenKey = k2.Key;
                s.Language = lang.SelectedIndex == 1 ? "auto" : "he"; s.MaxMinutes = mins[max.SelectedIndex]; s.StartWithWindows = auto.Checked; s.AutoUpdate = upd.Checked;
                s.MailTo = mt; s.AttachAudio = attach.Checked; s.GmailUser = g; if (p != s.GmailPass) s.GmailPass = p; s.AutoMail = am.Checked;
                s.Save(); Close();
            }); ok.Location = new Point(Ui.S(W - 20 - 130), Ui.S(y));
            var no = new Pill("ביטול", Ui.Soft, 100, (a, b) => Close()); no.Location = new Point(Ui.S(20), Ui.S(y));
            Controls.Add(ok); Controls.Add(no); CancelButton = no;
            int h = Ui.S(y + 52), avail = Screen.FromPoint(Cursor.Position).WorkingArea.Height - Ui.S(50);
            ClientSize = new Size(Ui.S(W) + (h > avail ? SystemInformation.VerticalScrollBarWidth : 0), Math.Min(h, avail));
        }
        void Put(Control c, int h) { c.SetBounds(Ui.S(20), Ui.S(y), Ui.S(W - 40), Ui.S(h)); Controls.Add(c); y += h + 4; }
        void Title(string t) { y += 4; Put(new Label { Text = t, Font = Ui.F(11.5f, true), ForeColor = Ui.Teal, TextAlign = ContentAlignment.MiddleLeft }, 28); }
        T Row<T>(string t, T c) where T : Control
        {
            var l = new Label { Text = t, TextAlign = ContentAlignment.MiddleLeft }; l.SetBounds(Ui.S(W - 20 - 220), Ui.S(y), Ui.S(220), Ui.S(30));
            c.SetBounds(Ui.S(20), Ui.S(y), Ui.S(W - 40 - 230), Ui.S(30)); Controls.Add(c); Controls.Add(l); y += 36; return c;
        }
        CheckBox Check(string t, bool v) { var c = new CheckBox { Text = t, Checked = v }; Put(c, 28); return c; }
    }

    class KeyBox : TextBox
    {
        public int Mods, Key;
        public KeyBox(int m, int k) { Mods = m; Key = k; ReadOnly = true; BackColor = Ui.Pale; TextAlign = HorizontalAlignment.Center; RightToLeft = RightToLeft.No; Text = Ui.KeyName(m, k); }
        protected override bool ProcessCmdKey(ref Message msg, Keys d)
        {
            var k = d & Keys.KeyCode;
            if (k == Keys.Tab || k == Keys.Escape) return base.ProcessCmdKey(ref msg, d);
            if (k == Keys.ShiftKey || k == Keys.ControlKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return true;
            int m = ((d & Keys.Alt) != 0 ? 1 : 0) | ((d & Keys.Control) != 0 ? 2 : 0) | ((d & Keys.Shift) != 0 ? 4 : 0);
            bool fn = k >= Keys.F1 && k <= Keys.F24 || k == Keys.Pause || k == Keys.Scroll;
            if (!fn && (m & 3) == 0) { Text = "הוסף גם Ctrl או Alt"; return true; } // אחרת אי אפשר יהיה להקליד את האות
            if (k == Keys.F12 && m == 0) { Text = "F12 שמור ל-Windows"; return true; }
            Mods = m; Key = (int)k; Text = Ui.KeyName(m, Key); return true;
        }
    }
}
