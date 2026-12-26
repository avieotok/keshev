using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Mail;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Keshev
{
    // ---------- תיקיות ----------
    static class Paths
    {
        public static readonly string Base = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Keshev");
        public static string Engine { get { return Path.Combine(Base, "engine"); } }
        public static string Models { get { return Path.Combine(Base, "models"); } }
        public static string Recordings { get { return Path.Combine(Base, "recordings"); } }
        public static string Temp { get { return Path.Combine(Base, "temp"); } }
        public static string Settings { get { return Path.Combine(Base, "settings.txt"); } }
        public static string InstalledExe { get { return Path.Combine(Base, "Keshev.exe"); } }
        public static void Ensure()
        {
            foreach (var d in new[] { Base, Models, Recordings, Temp }) Directory.CreateDirectory(d);
        }
    }

    // ---------- הגדרות ----------
    class Settings
    {
        public int RecMods = 4, RecKey = 0x79;      // Shift+F10
        public int OpenMods = 4, OpenKey = 0x7A;    // Shift+F11
        public string Language = "he";              // he / auto
        public string GmailUser = "", GmailPassEnc = "", MailTo = "";
        public bool RecordOnly = false, AutoMail = false, AttachAudio = true, StartWithWindows = true;
        public int MaxMinutes = 60;
        public bool AutoUpdate = true;

        public static Settings Load()
        {
            var s = new Settings();
            if (!File.Exists(Paths.Settings)) return s;
            foreach (var line in File.ReadAllLines(Paths.Settings, Encoding.UTF8))
            {
                int i = line.IndexOf('=');
                if (i < 1) continue;
                var f = typeof(Settings).GetField(line.Substring(0, i));
                if (f == null) continue;
                try { f.SetValue(s, Convert.ChangeType(line.Substring(i + 1), f.FieldType, CultureInfo.InvariantCulture)); }
                catch (FormatException) { }
            }
            return s;
        }
        public void Save()
        {
            var sb = new StringBuilder();
            foreach (var f in typeof(Settings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                sb.Append(f.Name).Append('=').Append(Convert.ToString(f.GetValue(this), CultureInfo.InvariantCulture)).Append("\r\n");
            File.WriteAllText(Paths.Settings, sb.ToString(), Encoding.UTF8);
        }
        // הסיסמה נשמרת מוצפנת, ורק משתמש ה-Windows הזה יכול לפענח אותה
        public string GmailPass
        {
            get
            {
                if (GmailPassEnc == "") return "";
                try
                {
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                        Convert.FromBase64String(GmailPassEnc), null, DataProtectionScope.CurrentUser));
                }
                catch (CryptographicException) { return ""; }
                catch (FormatException) { return ""; }
            }
            set
            {
                GmailPassEnc = value == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            }
        }
        public bool GmailReady { get { return GmailUser != "" && GmailPassEnc != ""; } }
    }

    // ---------- הקלטה אחת ברשימה ----------
    class Rec
    {
        public string Id;   // 2026-12-26_18-40-05
        public string Wav { get { return Path.Combine(Paths.Recordings, Id + ".wav"); } }
        public string Txt { get { return Path.Combine(Paths.Recordings, Id + ".txt"); } }
        public string NameFile { get { return Path.Combine(Paths.Recordings, Id + ".name"); } }
        public DateTime When
        {
            get
            {
                DateTime d;
                return DateTime.TryParseExact(Id, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out d) ? d : File.GetCreationTime(Wav);
            }
        }
        public string Name
        {
            get { return File.Exists(NameFile) ? File.ReadAllText(NameFile, Encoding.UTF8) : ""; }
            set { if (value == "") File.Delete(NameFile); else File.WriteAllText(NameFile, value, Encoding.UTF8); }
        }
        public bool HasText { get { return File.Exists(Txt); } }
        public string Text
        {
            get { return HasText ? File.ReadAllText(Txt, Encoding.UTF8) : ""; }
            set { File.WriteAllText(Txt, value, Encoding.UTF8); }
        }
        public TimeSpan Length
        {
            get
            {
                try { return TimeSpan.FromSeconds(Math.Max(0, new FileInfo(Wav).Length - 44) / 32000.0); }
                catch (IOException) { return TimeSpan.Zero; }
            }
        }
        public void Delete() { File.Delete(Wav); File.Delete(Txt); File.Delete(NameFile); File.Delete(OnlyFile); }
        // סימון "הקלטה בלבד": לא מתמללים לבד, גם אחרי הפעלה מחדש
        string OnlyFile { get { return Path.Combine(Paths.Recordings, Id + ".only"); } }
        public bool Only
        {
            get { return File.Exists(OnlyFile); }
            set { if (value) File.WriteAllText(OnlyFile, ""); else File.Delete(OnlyFile); }
        }

        public static List<Rec> All()
        {
            var l = new List<Rec>();
            foreach (var f in Directory.GetFiles(Paths.Recordings, "*.wav"))
                l.Add(new Rec { Id = Path.GetFileNameWithoutExtension(f) });
            l.Sort((a, b) => string.CompareOrdinal(b.Id, a.Id));
            return l;
        }
        public static string Clock(TimeSpan t)
        {
            return t.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                                     : string.Format("{0:00}:{1:00}", t.Minutes, t.Seconds);
        }
    }

    // ---------- מיקרופון ----------
    class Recorder
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct WaveFormat { public ushort Tag, Channels; public uint Rate, AvgBytes; public ushort Align, Bits, Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct WaveHdr { public IntPtr Data; public uint Len, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }
        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, IntPtr dev, ref WaveFormat f, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);

        const int Buffers = 10, BufBytes = 3200; // 100ms
        Thread thread; volatile bool stop;
        public Rec Current;
        public DateTime Started;
        public volatile int Peak;          // העוצמה הגבוהה ביותר עד כה
        public volatile int Level;         // עוצמה רגעית
        public Action<Rec, string> Finished;   // נקרא מתהליכון ההקלטה: הקלטה, שגיאה
        long recorded;
        public long Recorded { get { return Interlocked.Read(ref recorded); } }   // בבתים, מה שכבר נכתב לקובץ
        public bool Active { get { return thread != null; } }

        public void Start(int maxMinutes)
        {
            if (Active) return;
            stop = false; Peak = 0; Level = 0; Interlocked.Exchange(ref recorded, 0);
            Started = DateTime.Now;
            var rec = Current = new Rec { Id = Started.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) };
            thread = new Thread(() =>
            {
                string err = null;
                try { err = Run(rec, maxMinutes); }
                catch (Exception e) { err = "ההקלטה נעצרה: " + e.Message; }
                thread = null;
                Finished(rec, err);
            });
            thread.Priority = ThreadPriority.AboveNormal;
            thread.IsBackground = true;
            thread.Start();
        }
        public void Stop() { stop = true; }
        public void StopAndWait() { var t = thread; stop = true; if (t != null) t.Join(3000); }

        string Run(Rec rec, int maxMinutes)
        {
            var fmt = new WaveFormat { Tag = 1, Channels = 1, Rate = 16000, AvgBytes = 32000, Align = 2, Bits = 16 };
            using (var evt = new AutoResetEvent(false))
            {
                IntPtr h;
                int r = waveInOpen(out h, new IntPtr(-1), ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x50000);
                if (r != 0) return "לא ניתן לפתוח את המיקרופון (קוד " + r + "). בדוק שמחובר מיקרופון, ושב-Windows מותר לאפליקציות להשתמש בו.";
                int size = Marshal.SizeOf(typeof(WaveHdr));
                var hdr = new IntPtr[Buffers]; var data = new IntPtr[Buffers];
                var managed = new byte[BufBytes];
                string err = null;
                try
                {
                    SetThreadExecutionState(0x80000001); // שהמחשב לא יירדם באמצע שיחה
                    for (int i = 0; i < Buffers; i++)
                    {
                        data[i] = Marshal.AllocHGlobal(BufBytes); hdr[i] = Marshal.AllocHGlobal(size);
                        Marshal.StructureToPtr(new WaveHdr { Data = data[i], Len = BufBytes }, hdr[i], false);
                        waveInPrepareHeader(h, hdr[i], size); waveInAddBuffer(h, hdr[i], size);
                    }
                    r = waveInStart(h);
                    if (r != 0) return "המיקרופון לא התחיל להקליט (קוד " + r + ").";
                    using (var fs = new FileStream(rec.Wav, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
                    {
                        Wav.Header(fs, 0);
                        int next = 0; long total = 0; var lastData = DateTime.UtcNow; int sinceHeader = 0;
                        bool resetDone = false;
                        while (true)
                        {
                            if (!resetDone)
                            {
                                evt.WaitOne(200);
                                if (stop || total >= maxMinutes * 60L * 32000) { waveInReset(h); resetDone = true; }
                            }
                            int got = 0;
                            while (got < Buffers)
                            {
                                var w = (WaveHdr)Marshal.PtrToStructure(hdr[next], typeof(WaveHdr));
                                if ((w.Flags & 1) == 0) break;
                                int n = (int)w.Recorded;
                                if (n > 0)
                                {
                                    Marshal.Copy(data[next], managed, 0, n);
                                    fs.Write(managed, 0, n); total += n; sinceHeader += n; lastData = DateTime.UtcNow;
                                    int p = 0;
                                    for (int k = 0; k + 1 < n; k += 2) { int v = Math.Abs((int)(short)(managed[k] | managed[k + 1] << 8)); if (v > p) p = v; }
                                    Level = p; if (p > Peak) Peak = p;
                                }
                                got++;
                                if (!resetDone)
                                {
                                    w.Flags &= ~1u; w.Recorded = 0;
                                    Marshal.StructureToPtr(w, hdr[next], false);
                                    waveInAddBuffer(h, hdr[next], size);
                                }
                                next = (next + 1) % Buffers;
                            }
                            if (sinceHeader > 64000) { Wav.Header(fs, total); fs.Flush(); sinceHeader = 0; } // נשמר גם אם יש הפסקת חשמל
                            fs.Flush(); Interlocked.Exchange(ref recorded, total);
                            if (resetDone) break;
                            if ((DateTime.UtcNow - lastData).TotalSeconds > 5)
                            { err = "המיקרופון התנתק. מה שהוקלט עד עכשיו נשמר."; waveInReset(h); break; }
                        }
                        Wav.Header(fs, total);
                    }
                }
                finally
                {
                    waveInReset(h);
                    for (int i = 0; i < Buffers; i++)
                    {
                        if (hdr[i] != IntPtr.Zero) { waveInUnprepareHeader(h, hdr[i], size); Marshal.FreeHGlobal(hdr[i]); }
                        if (data[i] != IntPtr.Zero) Marshal.FreeHGlobal(data[i]);
                    }
                    waveInClose(h);
                    SetThreadExecutionState(0x80000000);
                }
                return err;
            }
        }
    }

    // ---------- קובצי קול ----------
    static class Wav
    {
        public static void Header(FileStream fs, long dataLen)
        {
            fs.Position = 0;
            var w = new BinaryWriter(fs);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write((uint)(36 + dataLen)); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write((uint)dataLen); w.Flush();
            fs.Position = 44 + dataLen;
        }

        // עותק מוגבר לתמלול: עוזר כשהדובר רחוק מהמיקרופון
        public static void Boost(string src, string dst) { Boost(src, dst, 0, long.MaxValue); }
        public static void Boost(string src, string dst, long from, long to)
        {
            var hist = new long[32769]; long count = 0;
            var buf = new byte[1 << 16]; int n;
            using (var f = Open(src))
            {
                f.Position = 44 + from; long left = to - from;
                while ((n = Fill(f, buf, left)) > 1)
                {
                    left -= n;
                    for (int i = 0; i + 1 < n; i += 2) { hist[Math.Abs((int)(short)(buf[i] | buf[i + 1] << 8))]++; count++; }
                }
            }
            long over = 0; int peak = 32768;
            while (peak > 1 && over < count / 2000) over += hist[peak--];
            double gain = Math.Min(12.0, Math.Max(1.0, 26000.0 / peak));
            using (var f = Open(src))
            using (var o = new FileStream(dst, FileMode.Create, FileAccess.ReadWrite))
            {
                Header(o, 0); f.Position = 44 + from; long total = 0, left = to - from;
                while ((n = Fill(f, buf, left)) > 1)
                {
                    left -= n;
                    n &= ~1;
                    for (int i = 0; i < n; i += 2)
                    {
                        int v = (int)((short)(buf[i] | buf[i + 1] << 8) * gain);
                        v = Math.Max(-32768, Math.Min(32767, v));
                        buf[i] = (byte)v; buf[i + 1] = (byte)(v >> 8);
                    }
                    o.Write(buf, 0, n); total += n;
                }
                Header(o, total);
            }
        }
        // נפתח לקריאה גם בזמן שההקלטה עוד נכתבת
        static FileStream Open(string p) { return new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
        // מוצא רגע שקט לחתוך בו, כדי לא לחתוך באמצע מילה
        public static long Cut(string src, long from, long to)
        {
            const int frame = 3200; int cnt = (int)((to - from) / frame);
            if (cnt <= 20) return to;
            var e = new double[cnt]; var buf = new byte[frame];
            using (var f = Open(src))
            {
                f.Position = 44 + from;
                for (int i = 0; i < cnt; i++)
                {
                    int n = Fill(f, buf);
                    for (int k = 0; k + 1 < n; k += 2) e[i] += Math.Abs((int)(short)(buf[k] | buf[k + 1] << 8));
                }
            }
            int best = cnt - 2; double low = double.MaxValue;
            for (int i = cnt / 2; i < cnt - 2; i++) { double v = e[i - 1] + e[i] + e[i + 1]; if (v <= low) { low = v; best = i; } }
            return from + (long)best * frame + frame / 2;
        }
        static int Fill(Stream s, byte[] b) { return Fill(s, b, long.MaxValue); }
        static int Fill(Stream s, byte[] b, long max)
        {
            int t = 0, n, want = (int)Math.Min(b.Length, max);
            while (t < want && (n = s.Read(b, t, want - t)) > 0) t += n;
            return t;
        }

        static readonly int[] Steps = {7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767};
        static readonly int[] IdxAdj = { -1, -1, -1, -1, 2, 4, 6, 8 };

        // קובץ קטן פי 4 לשליחה במייל (IMA ADPCM)
        public static void Compress(string src, string dst)
        {
            const int block = 512, spb = (block - 4) * 2 + 1;
            using (var f = File.OpenRead(src))
            using (var w = new BinaryWriter(new FileStream(dst, FileMode.Create)))
            {
                long samples = Math.Max(0, f.Length - 44) / 2; long blocks = (samples + spb - 1) / spb; uint dl = (uint)(blocks * block);
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(52 + dl); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(20); w.Write((short)0x11); w.Write((short)1); w.Write(16000); w.Write(16000 * block / spb);
                w.Write((short)block); w.Write((short)4); w.Write((short)2); w.Write((short)spb);
                w.Write(Encoding.ASCII.GetBytes("fact")); w.Write(4); w.Write((uint)samples);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(dl);
                f.Position = 44; var buf = new byte[spb * 2]; var o = new byte[block]; int idx = 0;
                for (long b = 0; b < blocks; b++)
                {
                    int n = Fill(f, buf); Array.Clear(buf, n, buf.Length - n); Array.Clear(o, 0, block);
                    int pred = (short)(buf[0] | buf[1] << 8);
                    o[0] = buf[0]; o[1] = buf[1]; o[2] = (byte)idx;
                    for (int i = 1; i < spb; i++)
                    {
                        int diff = (short)(buf[2 * i] | buf[2 * i + 1] << 8) - pred, code = 0, step = Steps[idx], delta = step >> 3;
                        if (diff < 0) { code = 8; diff = -diff; }
                        if (diff >= step) { code |= 4; diff -= step; delta += step; }
                        if (diff >= step >> 1) { code |= 2; diff -= step >> 1; delta += step >> 1; }
                        if (diff >= step >> 2) { code |= 1; delta += step >> 2; }
                        pred = Math.Max(-32768, Math.Min(32767, (code & 8) != 0 ? pred - delta : pred + delta));
                        idx = Math.Max(0, Math.Min(88, idx + IdxAdj[code & 7]));
                        o[4 + (i - 1) / 2] |= (byte)((i & 1) == 1 ? code : code << 4);
                    }
                    w.Write(o);
                }
            }
        }
    }

    // ---------- מודל תמלול ----------
    class Model
    {
        public string File, Url, Lang, Title, Sha1; public bool Shrink; public long NeedBytes;
        public string FullPath { get { return Path.Combine(Paths.Models, File); } }
        public bool Ready { get { return System.IO.File.Exists(FullPath); } }

        public static readonly Model Hebrew = new Model
        {
            File = "hebrew.bin", Lang = "he", Title = "תמלול בעברית", Shrink = true, NeedBytes = 2900L << 20,
            Url = "https://huggingface.co/ivrit-ai/whisper-large-v3-turbo-ggml/resolve/main/ggml-model.bin"
        };
        public static readonly Model Any = new Model
        {
            File = "anylang.bin", Lang = "auto", Title = "תמלול בשפות אחרות", NeedBytes = 1000L << 20,
            Sha1 = "01bf15bedffe9f39d65c1b6ff9b687ea91f59e0e",
            Url = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q8_0.bin"
        };
        public static Model For(string lang) { return lang == "auto" ? Any : Hebrew; }

        public void Download(Action<int, string> progress)
        {
            var part = FullPath + ".part";
            var free = new DriveInfo(Path.GetPathRoot(Paths.Base)).AvailableFreeSpace;
            long have = System.IO.File.Exists(part) ? new FileInfo(part).Length : 0;
            if (free + have < NeedBytes) throw new IOException("אין מספיק מקום פנוי בדיסק. צריך כ-" + (NeedBytes >> 30) + "." + ((NeedBytes >> 20) % 1024 * 10 / 1024) + " ג'יגה.");
            long totalLen = -1; int fails = 0;
            while (true)
            {
                have = System.IO.File.Exists(part) ? new FileInfo(part).Length : 0;
                if (totalLen > 0 && have >= totalLen) break;
                try
                {
                    var rq = (HttpWebRequest)WebRequest.Create(Url);
                    rq.UserAgent = "Keshev/1.0"; rq.Timeout = 30000; rq.ReadWriteTimeout = 60000;
                    if (rq.Proxy != null) rq.Proxy.Credentials = CredentialCache.DefaultCredentials;
                    if (have > 0) rq.AddRange(have);
                    using (var rs = (HttpWebResponse)rq.GetResponse())
                    {
                        bool resumed = rs.StatusCode == HttpStatusCode.PartialContent;
                        if (!resumed) have = 0;
                        totalLen = rs.ContentLength > 0 ? have + rs.ContentLength : -1;
                        if (totalLen < 100L << 20 && Environment.GetEnvironmentVariable("KESHEV_TEST") == null)
                            throw new InvalidDataException("השרת לא החזיר את הקובץ הנכון. ייתכן שהרשת במשרד חוסמת את האתר huggingface.co.");
                        using (var s = rs.GetResponseStream())
                        using (var o = new FileStream(part, resumed ? FileMode.Append : FileMode.Create))
                        {
                            var buf = new byte[1 << 17]; int n; int last = -1;
                            while ((n = s.Read(buf, 0, buf.Length)) > 0)
                            {
                                o.Write(buf, 0, n); have += n; fails = 0;
                                int pc = (int)(have * 100 / totalLen);
                                if (pc != last) { last = pc; progress(pc, "מוריד: " + Title + "  " + (have >> 20) + " מתוך " + (totalLen >> 20) + " מגה"); }
                            }
                        }
                    }
                }
                catch (WebException e)
                {
                    var r = e.Response as HttpWebResponse;
                    if (r != null && r.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { System.IO.File.Delete(part); continue; }
                    if (r != null && (int)r.StatusCode < 500) throw new IOException("ההורדה נחסמה (" + (int)r.StatusCode + "). ייתכן שהרשת במשרד חוסמת את האתר huggingface.co.");
                    if (++fails > 5) throw new IOException("אין חיבור לאתר ההורדה. בדוק את האינטרנט ולחץ שוב, ההורדה תמשיך מאותו מקום.");
                    Thread.Sleep(3000);
                }
                catch (InvalidDataException) { throw; }
                catch (IOException)
                {
                    if (++fails > 5) throw;
                    Thread.Sleep(3000);
                }
            }
            progress(100, "בודק את הקובץ...");
            using (var f = System.IO.File.OpenRead(part))
            {
                var m = new byte[4]; f.Read(m, 0, 4);
                bool ok = BitConverter.ToUInt32(m, 0) == 0x67676d6c;
                if (ok && Sha1 != null)
                {
                    f.Position = 0;
                    using (var sha = SHA1.Create()) ok = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant() == Sha1;
                }
                if (!ok) { f.Close(); System.IO.File.Delete(part); throw new InvalidDataException("הקובץ שירד פגום. לחץ שוב על הורדה."); }
            }
            if (Shrink)
            {
                progress(100, "מכין גרסה מהירה למחשב שלך, עוד רגע...");
                string log; var small = File + ".q8";
                int code = Engine.Exec("whisper-quantize.exe", "models/" + File + ".part models/" + small + " q8_0", null, out log);
                var sp = Path.Combine(Paths.Models, small);
                if (code == 0 && System.IO.File.Exists(sp) && new FileInfo(sp).Length > new FileInfo(part).Length / 3)
                { System.IO.File.Delete(part); System.IO.File.Move(sp, FullPath); return; }
                System.IO.File.Delete(sp); // לא הצליח להקטין: משתמשים בקובץ המלא
            }
            System.IO.File.Move(part, FullPath);
        }
    }

    // ---------- מנוע התמלול (רץ על המחשב, שום דבר לא נשלח לאינטרנט) ----------
    static class Engine
    {
        const string Version = "whisper-1.9.2-a";
        public static void Unpack()
        {
            var mark = Path.Combine(Paths.Engine, "version.txt");
            if (File.Exists(mark) && File.ReadAllText(mark) == Version) return;
            if (Directory.Exists(Paths.Engine)) Directory.Delete(Paths.Engine, true);
            Directory.CreateDirectory(Paths.Engine);
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("engine.zip"))
            using (var z = new ZipArchive(s, ZipArchiveMode.Read))
                foreach (var e in z.Entries)
                    using (var i = e.Open())
                    using (var o = File.Create(Path.Combine(Paths.Engine, e.Name)))
                        i.CopyTo(o);
            File.WriteAllText(mark, Version);
        }

        static Process running; static readonly object gate = new object();
        public static void KillRunning()
        {
            lock (gate) { try { if (running != null && !running.HasExited) running.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
        }

        public static int Exec(string exe, string args, Action<string> onLine, out string log)
        {
            var sb = new StringBuilder();
            var p = new Process();
            p.StartInfo = new ProcessStartInfo(Path.Combine(Paths.Engine, exe), args)
            {
                WorkingDirectory = Paths.Base, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            DataReceivedEventHandler h = (s, e) =>
            {
                if (e.Data == null) return;
                lock (sb) { if (sb.Length < 20000) sb.AppendLine(e.Data); }
                if (onLine != null) onLine(e.Data);
            };
            p.OutputDataReceived += h; p.ErrorDataReceived += h;
            lock (gate) { p.Start(); running = p; }
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { } // שהמחשב יישאר מהיר בזמן תמלול
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            p.WaitForExit();
            lock (gate) running = null;
            log = sb.ToString();
            int code = p.ExitCode; p.Dispose();
            return code;
        }

        public static string Transcribe(Rec rec, Model model, Action<int> progress)
        {
            var t = Transcribe(rec, model, 0, long.MaxValue, progress);
            return t == "" ? "(לא זוהה דיבור בהקלטה)" : t;
        }
        public static string Transcribe(Rec rec, Model model, long from, long to, Action<int> progress)
        {
            var wav = Path.Combine(Paths.Temp, "job.wav"); var srt = Path.Combine(Paths.Temp, "job.srt");
            File.Delete(srt);
            Wav.Boost(rec.Wav, wav, from, to);
            int threads = Math.Max(2, Math.Min(8, Environment.ProcessorCount - 2));
            string log;
            // נתיבים יחסיים באנגלית בלבד, כדי שיעבוד גם כששם המשתמש ב-Windows בעברית
            int code = Exec("whisper-cli.exe", "-m models/" + model.File + " -f temp/job.wav -l " + model.Lang + " -t " + threads +
                " --vad --vad-model engine/vad.bin -osrt -of temp/job -np -pp", line =>
                {
                    int i = line.IndexOf("progress =", StringComparison.Ordinal);
                    if (i < 0) return;
                    int v; if (int.TryParse(line.Substring(i + 10).Trim(' ', '%'), out v)) progress(Math.Max(0, Math.Min(99, v)));
                }, out log);
            File.Delete(wav);
            if (code != 0) throw new InvalidOperationException("התמלול נכשל (קוד " + code + ").\r\n" + Tail(log));
            var text = File.Exists(srt) ? ParseSrt(File.ReadAllText(srt, Encoding.UTF8), from / 32000.0) : "";
            File.Delete(srt);
            return text;
        }
        static string Tail(string s) { return s.Length > 400 ? s.Substring(s.Length - 400) : s; }

        public static string ParseSrt(string s, double offset)
        {
            var sb = new StringBuilder(); string prev = null; int repeats = 0;
            foreach (var blk in s.Replace("\r", "").Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var ln = blk.Trim('\n').Split('\n');
                if (ln.Length < 3 || ln[1].Length < 8) continue;
                var text = string.Join(" ", ln, 2, ln.Length - 2).Trim();
                if (text == "") continue;
                if (text == prev) { if (++repeats >= 2) continue; } else repeats = 0; // חזרות סרק
                prev = text;
                TimeSpan at; TimeSpan.TryParse(ln[1].Substring(0, 8), CultureInfo.InvariantCulture, out at);
                sb.Append('[').Append(Rec.Clock(at + TimeSpan.FromSeconds(offset))).Append("] ").Append(text).Append("\r\n");
            }
            return sb.ToString().Trim();
        }
    }

    // ---------- עדכון עצמי מ-GitHub ----------
    static class Updater
    {
        const string Site = "https://github.com/avieotok/keshev/releases/latest/download/";
        public static string NewExe { get { return Path.Combine(Paths.Temp, "Keshev.new.exe"); } }
        static string OldExe { get { return Path.Combine(Paths.Base, "Keshev.old.exe"); } }
        public static Version Mine { get { return Assembly.GetExecutingAssembly().GetName().Version; } }
        public static Version Of(string exe) { return AssemblyName.GetAssemblyName(exe).Version; }
        static byte[] Get(string name)
        {
            var rq = (HttpWebRequest)WebRequest.Create(Site + name);
            rq.UserAgent = "Keshev"; rq.Timeout = 60000; rq.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            if (rq.Proxy != null) rq.Proxy.Credentials = CredentialCache.DefaultCredentials;
            using (var rs = rq.GetResponse()) using (var s = rs.GetResponseStream()) using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
        }
        // מוריד ובודק גרסה חדשה. מחזיר null אם אין חדשה. לא נוגע עדיין בתוכנה המותקנת
        public static string Fetch()
        {
            string ver = null, sha = null;
            foreach (var l in Encoding.UTF8.GetString(Get("update.txt")).Split('\n'))
            { if (l.StartsWith("version=")) ver = l.Substring(8).Trim(); if (l.StartsWith("windows=")) sha = l.Substring(8).Trim(); }
            if (ver == null || sha == null || new Version(ver + ".0.0") <= Mine) return null;
            var zip = Get("Keshev-Windows.zip");
            using (var h = SHA256.Create())
                if (BitConverter.ToString(h.ComputeHash(zip)).Replace("-", "").ToLowerInvariant() != sha) throw new InvalidDataException("קובץ העדכון לא תקין");
            using (var z = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            using (var i = z.GetEntry("Keshev.exe").Open()) using (var o = File.Create(NewExe)) i.CopyTo(o);
            if (Of(NewExe) != new Version(ver + ".0.0")) throw new InvalidDataException("קובץ העדכון פגום");
            return ver;
        }
        // מחליף את התוכנה. אם משהו נכשל, הגרסה הקודמת חוזרת למקומה
        public static void Swap()
        {
            File.Delete(OldExe);
            if (File.Exists(Paths.InstalledExe)) File.Move(Paths.InstalledExe, OldExe);
            try { File.Move(NewExe, Paths.InstalledExe); }
            catch (IOException) { if (File.Exists(OldExe)) File.Move(OldExe, Paths.InstalledExe); throw; }
        }
        public static void Clean() { try { File.Delete(OldExe); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // ---------- מייל ----------
    static class Mailer
    {
        const long MaxAudio = 17L << 20;
        public static string Subject(Rec r)
        {
            return (r.HasText ? "תמלול שיחה" : "הקלטת שיחה") + (r.Name == "" ? "" : " - " + r.Name) + " " + r.When.ToString("dd/MM/yyyy HH:mm");
        }
        static string Body(Rec r, string note)
        {
            return "שיחה מתאריך " + r.When.ToString("dd/MM/yyyy HH:mm") + ", אורך " + Rec.Clock(r.Length) + "\r\n" +
                   (r.Name == "" ? "" : "עם: " + r.Name + "\r\n") + note + "\r\n" + (r.HasText ? r.Text : "(הקלטה בלבד, ללא תמלול)");
        }
        static string Audio(Rec r, Settings s, out string note)
        {
            note = "";
            if (!s.AttachAudio && r.HasText) return null;
            var f = Path.Combine(Paths.Temp, r.Id + ".wav");
            Wav.Compress(r.Wav, f);
            if (new FileInfo(f).Length <= MaxAudio) return f;
            File.Delete(f);
            note = "(ההקלטה ארוכה מדי לצירוף למייל, והיא שמורה במחשב)\r\n";
            return null;
        }
        public static void Gmail(Rec r, Settings s, string to)
        {
            string note; var audio = Audio(r, s, out note);
            try
            {
                using (var m = new MailMessage(s.GmailUser, to))
                using (var c = new SmtpClient("smtp.gmail.com", 587))
                {
                    m.Subject = Subject(r); m.SubjectEncoding = Encoding.UTF8;
                    m.Body = "<div dir=\"rtl\" style=\"font:16px Arial;white-space:pre-wrap\">" + WebUtility.HtmlEncode(Body(r, note)) + "</div>";
                    m.IsBodyHtml = true; m.BodyEncoding = Encoding.UTF8;
                    if (audio != null) m.Attachments.Add(new Attachment(audio, "audio/wav"));
                    c.EnableSsl = true; c.Timeout = 180000; c.UseDefaultCredentials = false;
                    c.Credentials = new NetworkCredential(s.GmailUser, s.GmailPass);
                    c.Send(m);
                }
            }
            finally { if (audio != null) File.Delete(audio); }
        }
        // פותח טיוטה ב-Outlook, והמשתמש לוחץ "שלח". מחזיר false אם אין Outlook קלאסי
        public static bool Outlook(Rec r, Settings s, string to)
        {
            var t = Type.GetTypeFromProgID("Outlook.Application");
            if (t == null) return false;
            string note; var audio = Audio(r, s, out note);
            try
            {
                var app = Activator.CreateInstance(t);
                var mail = t.InvokeMember("CreateItem", BindingFlags.InvokeMethod, null, app, new object[] { 0 });
                var mt = mail.GetType();
                mt.InvokeMember("To", BindingFlags.SetProperty, null, mail, new object[] { to });
                mt.InvokeMember("Subject", BindingFlags.SetProperty, null, mail, new object[] { Subject(r) });
                mt.InvokeMember("Body", BindingFlags.SetProperty, null, mail, new object[] { Body(r, note) });
                if (audio != null)
                {
                    var at = mt.InvokeMember("Attachments", BindingFlags.GetProperty, null, mail, null);
                    at.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, at, new object[] { audio });
                }
                mt.InvokeMember("Display", BindingFlags.InvokeMethod, null, mail, null);
                return true;
            }
            catch (COMException) { return false; }
            catch (TargetInvocationException) { return false; }
            finally { if (audio != null) File.Delete(audio); }
        }
        public static string FullText(Rec r) { return Body(r, ""); }
    }
}
