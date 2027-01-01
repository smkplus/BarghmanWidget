using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

class Outage { public DateTime Start, End; public string Title; public bool Guess; public int Chance; }

static class Api
{
    const string Base = "https://api.bargheman.com/api/ebills/";
    static string Str(IDictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v != null ? v.ToString() : ""; }

    public static string TokenFrom(string s)
    {
        s = s.Trim();
        if (!s.StartsWith("{")) return s;
        try
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s);
            return Str(d, "_token") != "" ? Str(d, "_token") : Str(d, "token");
        }
        catch { return ""; }
    }

    static object Call(string token, string path, object body)
    {
        for (int i = 1; ; i++)
        {
            try { return Once(token, path, body); }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (i >= 3 || (r != null && (int)r.StatusCode < 500)) throw;
                System.Threading.Thread.Sleep(2000 * i);
            }
        }
    }

    static object Once(string token, string path, object body)
    {
        var req = (HttpWebRequest)WebRequest.Create(Base + path);
        req.Proxy = null; req.Timeout = 30000; req.UserAgent = "Mozilla/5.0";
        req.Headers["Authorization"] = "Bearer " + token;
        var json = new JavaScriptSerializer();
        if (body != null)
        {
            req.Method = "POST"; req.ContentType = "application/json; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes(json.Serialize(body));
            using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
        }
        using (var res = req.GetResponse())
        using (var reader = new StreamReader(res.GetResponseStream()))
        {
            var root = json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
            if (Str(root, "status") == "401" || Str(root, "status") == "561") throw new UnauthorizedAccessException();
            if (Str(root, "status") != "200") throw new Exception(Str(root, "message"));
            object data; root.TryGetValue("data", out data); return data;
        }
    }

    public static string Jalali(DateTime d)
    {
        var p = new PersianCalendar();
        return string.Format(CultureInfo.InvariantCulture, "{0:0000}/{1:00}/{2:00}", p.GetYear(d), p.GetMonth(d), p.GetDayOfMonth(d));
    }

    static DateTime Parse(string date, string time)
    {
        var d = date.Split('/').Select(int.Parse).ToArray();
        var t = time.Split(':').Select(int.Parse).ToArray();
        return new PersianCalendar().ToDateTime(d[0], d[1], d[2], t[0] % 24, t[1], 0, 0);
    }

    public static List<Outage> Load(string token, DateTime from, DateTime to)
    {
        var result = new List<Outage>();
        var data = (IDictionary<string, object>)Call(token, "GetBills", null);
        foreach (IDictionary<string, object> bill in (IEnumerable)data["bill_data"])
        {
            var list = Call(token, "PlannedBlackoutsReport", new Dictionary<string, string> {
                { "bill_id", Str(bill, "bill_identifier") },
                { "from_date", Jalali(from) },
                { "to_date", Jalali(to) } }) as IEnumerable;
            if (list == null) continue;
            foreach (IDictionary<string, object> o in list)
            {
                var start = Parse(Str(o, "outage_date"), Str(o, "outage_start_time"));
                var end = Parse(Str(o, "outage_date"), Str(o, "outage_stop_time"));
                if (end <= start) end = end.AddDays(1);
                result.Add(new Outage { Start = start, End = end, Title = Str(bill, "bill_title") });
            }
        }
        return result.OrderBy(o => o.Start).ToList();
    }
}

static class History
{
    static readonly string Db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BarghHistory.txt");
    public static readonly List<Outage> Records = new List<Outage>();
    public static readonly HashSet<DateTime> Seen = new HashSet<DateTime>(); // days we have data for
    const string F = "yyyy-MM-dd HH:mm";
    public const string Local = "ثبت خودکار"; // power cut noticed by this PC, not reported by the API
    static DateTime Date(string v) { return DateTime.ParseExact(v, F, CultureInfo.InvariantCulture); }
    static string Str(DateTime d) { return d.ToString(F, CultureInfo.InvariantCulture); }

    public static void Load()
    {
        try
        {
            foreach (var p in File.ReadAllLines(Db).Select(x => x.Split(';')))
                if (p[0] == "D") Seen.Add(Date(p[1]));
                else Records.Add(new Outage { Start = Date(p[1]), End = Date(p[2]), Title = p[3] });
        }
        catch { }
    }

    public static void Merge(List<Outage> fetched, DateTime from, DateTime to)
    {
        var days = new HashSet<DateTime>(fetched.Select(o => o.Start.Date));
        Records.RemoveAll(o => o.Title != Local && days.Contains(o.Start.Date));
        Records.AddRange(fetched);
        for (var d = from; d <= to; d = d.AddDays(1)) Seen.Add(d);
        Save();
    }

    public static void AddLocal(DateTime start, DateTime end)
    {
        Records.Add(new Outage { Start = start, End = end, Title = Local });
        Save();
    }

    static void Save()
    {
        try
        {
            var lines = Seen.Select(d => "D;" + Str(d)).Concat(Records.Select(o => "O;" + Str(o.Start) + ";" + Str(o.End) + ";" + o.Title.Replace(';', ' ')));
            var tmp = Db + ".tmp";
            using (var file = new FileStream(tmp, FileMode.Create))
            {
                var bytes = Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, lines));
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (File.Exists(Db)) File.Replace(tmp, Db, null);
            else File.Move(tmp, Db);
        }
        catch { }
    }

    public static bool Has(DateTime day) { return Records.Any(o => o.Start.Date == day); }

    // no outage for a week: the pattern is over, stop predicting
    public static bool Quiet { get { return !Records.Any(o => o.Start.Date >= DateTime.Today.AddDays(-7)); } }

    // same weekday over the last 4 weeks; with too little history, the last 7 days
    public static Outage Predict(DateTime day)
    {
        var today = DateTime.Today;
        if (Has(day) || Quiet) return null;
        var past = Seen.Where(d => d < today && d >= today.AddDays(-28)).ToList();
        var same = past.Where(d => d.DayOfWeek == day.DayOfWeek).ToList();
        if (same.Count < 2) same = past.Where(d => d >= today.AddDays(-7)).ToList();
        var official = Records.Where(r => r.Title != Local).ToList();
        var hit = same.Where(d => official.Any(r => r.Start.Date == d)).ToList();
        if (same.Count < 2 || hit.Count * 2 < same.Count) return null;
        var best = official.Where(r => hit.Contains(r.Start.Date)).GroupBy(r => r.Start.TimeOfDay)
            .OrderByDescending(x => x.Count()).ThenByDescending(x => x.Max(r => r.Start)).First().First();
        var start = day + best.Start.TimeOfDay;
        return new Outage { Start = start, End = start + (best.End - best.Start), Title = best.Title, Guess = true, Chance = hit.Count * 100 / same.Count };
    }
}

static class Ui
{
    public static readonly Color Bg = Color.FromArgb(22, 26, 41), Line = Color.FromArgb(44, 50, 74), Muted = Color.FromArgb(148, 155, 180),
        Mint = Color.FromArgb(61, 220, 151), Amber = Color.FromArgb(255, 190, 61), Coral = Color.FromArgb(255, 107, 107), Blue = Color.FromArgb(110, 168, 254);
    static readonly string Family = new[] { "Vazirmatn", "Segoe UI" }.FirstOrDefault(n => FontFamily.Families.Any(f => f.Name == n)) ?? "Tahoma";

    public static string Fa(string s) { return new string(s.Select(c => c >= '0' && c <= '9' ? (char)(c - '0' + 0x06F0) : c).ToArray()); }

    public static void Text(Graphics g, string s, float px, Color c, Rectangle r, StringAlignment align, bool bold = false, string family = null)
    {
        using (var f = new Font(family ?? Family, px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
        using (var b = new SolidBrush(c))
        using (var sf = new StringFormat(StringFormatFlags.DirectionRightToLeft | StringFormatFlags.NoWrap))
        {
            sf.Alignment = align; sf.LineAlignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(Fa(s), f, b, r, sf);
        }
    }

    public static void Bolt(Graphics g, Color c, int x, int y, float s)
    {
        var pts = new[] { 13, 1, 4, 14, 11, 14, 9, 23, 20, 9, 13, 9 };
        var p = new PointF[6];
        for (int i = 0; i < 6; i++) p[i] = new PointF(x + pts[i * 2] * s, y + pts[i * 2 + 1] * s);
        using (var b = new SolidBrush(c)) g.FillPolygon(b, p);
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
    public static void RoundWindow(Form f)
    {
        int round = 2;
        if (DwmSetWindowAttribute(f.Handle, 33, ref round, 4) == 0) return;
        var p = new GraphicsPath(); int d = 28, w = f.Width - d, h = f.Height - d;
        p.AddArc(0, 0, d, d, 180, 90); p.AddArc(w, 0, d, d, 270, 90);
        p.AddArc(w, h, d, d, 0, 90); p.AddArc(0, h, d, d, 90, 90);
        p.CloseFigure(); f.Region = new Region(p);
    }

    public static GraphicsPath Round(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    public static Graphics Begin(PaintEventArgs e, float k)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Bg); g.ScaleTransform(k, k);
        return g;
    }
}

static class Login
{
    static string Get(string url)
    {
        var req = (HttpWebRequest)WebRequest.Create(url); req.Proxy = null; req.Timeout = 3000;
        using (var res = req.GetResponse())
        using (var r = new StreamReader(res.GetResponseStream())) return r.ReadToEnd();
    }

    // one Chrome DevTools Protocol call
    static async Task<string> Send(object url, object message)
    {
        using (var ws = new ClientWebSocket())
        using (var cts = new CancellationTokenSource(5000))
        {
            await ws.ConnectAsync(new Uri((string)url), cts.Token);
            var data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(message));
            await ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, cts.Token);
            var buf = new byte[8192]; var all = new MemoryStream(); WebSocketReceiveResult r;
            do { r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token); all.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
            return Encoding.UTF8.GetString(all.ToArray());
        }
    }

    // opens bargheman's own login page and picks up the session once the user has signed in
    public static async Task<string> Run()
    {
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        var exes = new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" };
        var browser = exes.SelectMany(x => roots.Select(d => Path.Combine(d, x))).FirstOrDefault(File.Exists);
        if (browser == null) throw new Exception("مرورگر Edge یا Chrome پیدا نشد");
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var profile = Path.Combine(Path.GetTempPath(), "BarghLogin-" + port);
        Process.Start(browser, "--app=https://bargheman.com/auth --remote-debugging-port=" + port + " --user-data-dir=\"" + profile + "\" --no-first-run --no-default-browser-check --disable-sync --no-proxy-server --window-size=500,760");

        var local = "http://127.0.0.1:" + port + "/json/";
        var json = new JavaScriptSerializer();
        string token = null; int misses = 0; bool seen = false;
        for (int i = 0; i < 400 && token == null && misses < (seen ? 3 : 20); i++)
        {
            await Task.Delay(1000);
            try
            {
                var pages = json.Deserialize<List<Dictionary<string, object>>>(await Task.Run(() => Get(local + "list")))
                    .Where(x => (string)x["type"] == "page").ToList();
                if (pages.Count == 0) { misses++; continue; }
                seen = true; misses = 0;
                var page = pages.FirstOrDefault(x => ((string)x["url"]).Contains("bargheman.com"));
                if (page == null) continue;
                var reply = json.Deserialize<Dictionary<string, object>>(await Send(page["webSocketDebuggerUrl"],
                    new { id = 1, method = "Runtime.evaluate", @params = new { expression = "localStorage.getItem('user')", returnByValue = true } }));
                var result = (Dictionary<string, object>)((Dictionary<string, object>)reply["result"])["result"];
                object value;
                if (result.TryGetValue("value", out value) && value != null && Api.TokenFrom(value.ToString()).Length >= 20)
                    token = Api.TokenFrom(value.ToString());
            }
            catch { misses++; }
        }
        try
        {
            var v = json.Deserialize<Dictionary<string, object>>(Get(local + "version"));
            await Send(v["webSocketDebuggerUrl"], new { id = 2, method = "Browser.close" });
        }
        catch { }
        await Task.Delay(2000);
        try { Directory.Delete(profile, true); } catch { }
        return token;
    }
}

// three soft built-in tones, or the user's own wav / mp3
static class Sound
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int mciSendString(string command, StringBuilder reply, int length, IntPtr callback);
    static System.Media.SoundPlayer player;

    public static void Stop()
    {
        if (player != null) { player.Stop(); player = null; }
        mciSendString("close barghsnd", null, 0, IntPtr.Zero);
    }

    public static void Play(int tone, string file)
    {
        Stop();
        try
        {
            if (tone == 3 && File.Exists(file) && mciSendString("open \"" + file + "\" type mpegvideo alias barghsnd", null, 0, IntPtr.Zero) == 0)
            {
                mciSendString("play barghsnd", null, 0, IntPtr.Zero);
                return;
            }
            // each note: start second, frequency
            var notes = tone == 1 ? new double[] { 0, 1047, .35, 1047 } : new double[] { 0, 659, .18, 880 };
            player = new System.Media.SoundPlayer(tone == 2
                ? System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("lowpower.wav")
                : (Stream)Wave(notes, tone == 1 ? 5 : 6, tone == 1 ? .4 : 0));
            player.Play();
        }
        catch { }
    }

    static MemoryStream Wave(double[] notes, double decay, double overtone)
    {
        const int rate = 44100;
        int count = rate * 11 / 10;
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count * 2);
        for (int i = 0; i < count; i++)
        {
            double v = 0;
            for (int n = 0; n < notes.Length; n += 2)
            {
                var t = (double)i / rate - notes[n];
                if (t < 0) continue;
                var a = 2 * Math.PI * notes[n + 1] * t;
                v += Math.Min(1, t * 200) * Math.Exp(-decay * t) * (Math.Sin(a) + overtone * Math.Sin(2.76 * a));
            }
            w.Write((short)(Math.Max(-1, Math.Min(1, v * .35)) * 32000));
        }
        m.Position = 0;
        return m;
    }
}

class Toast : Form
{
    static Toast latest, test;
    public static void CloseTest() { if (test != null) test.Close(); test = null; }
    // where the user last dragged it; null means the top right corner
    public static Point? At;
    public static Action Moved;
    readonly string title, body; float k = 1;
    Point grab;
    bool held, moved;
    public Toast(string title, string body, bool stay = false)
    {
        this.title = title; this.body = body;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
        using (var g = CreateGraphics()) k = g.DpiX / 96f;
        Size = new Size((int)(340 * k), (int)(92 * k));
        var a = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(a.Right - Width - 14, a.Top + 14);
        if (At != null)
        {
            // keep it on screen even if the resolution or monitors changed since
            var wa = Screen.FromPoint(At.Value).WorkingArea;
            Location = new Point(Math.Max(wa.Left, Math.Min(At.Value.X, wa.Right - Width)), Math.Max(wa.Top, Math.Min(At.Value.Y, wa.Bottom - Height)));
        }
        // stays 4 seconds, then fades out; waits while the mouse is on it
        // the test popup stays until closed, so there is time to drag it into place
        if (stay) { CloseTest(); test = this; }
        latest = this;
        var shownAt = DateTime.Now;
        var t = new Timer { Interval = 30 };
        t.Tick += (s, e) =>
        {
            if (stay || held || Bounds.Contains(Cursor.Position)) { shownAt = DateTime.Now; Opacity = 1; return; }
            var fading = (DateTime.Now - shownAt).TotalSeconds - 4;
            if (fading >= 1) Close();
            else if (fading > 0) Opacity = 1 - fading;
        };
        t.Start();
        FormClosed += (s, e) => { t.Dispose(); if (latest == this) Sound.Stop(); };
    }
    // drag to move; a click without dragging closes it
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        held = true; moved = false; grab = e.Location;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (held && e.Button == MouseButtons.Left && (moved || Math.Abs(e.X - grab.X) > 4 || Math.Abs(e.Y - grab.Y) > 4))
        {
            moved = true;
            Location = new Point(Left + e.X - grab.X, Top + e.Y - grab.Y);
        }
        else Cursor = new Rectangle(300, 8, 26, 26).Contains((int)(e.X / k), (int)(e.Y / k)) ? Cursors.Hand : Cursors.SizeAll;
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!held) return;
        held = false;
        if (!moved) { Close(); return; }
        At = Location;
        if (Moved != null) Moved();
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void OnLoad(EventArgs e) { base.OnLoad(e); Ui.RoundWindow(this); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Ui.Begin(e, k);
        using (var b = new SolidBrush(Ui.Amber)) g.FillRectangle(b, 334, 0, 6, 92);
        Ui.Bolt(g, Ui.Amber, 264, 28, 1.5f);
        using (var p = Ui.Round(new Rectangle(300, 8, 26, 26), 8))
        using (var b = new SolidBrush(Ui.Line)) g.FillPath(b, p);
        using (var pen = new Pen(Color.White, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(pen, 308, 16, 318, 26);
            g.DrawLine(pen, 318, 16, 308, 26);
        }
        Ui.Text(g, title, 17, Color.White, new Rectangle(12, 16, 248, 30), StringAlignment.Near, true);
        Ui.Text(g, body, 13, Ui.Muted, new Rectangle(12, 48, 248, 26), StringAlignment.Near);
    }
}

class Widget : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string Dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static readonly string TokenFile = Path.Combine(Dir, "BarghWidget.dat"), CfgFile = Path.Combine(Dir, "BarghWidget.ini");
    // exists while the app runs; its write time is the last moment the PC was known to be on
    static readonly string BeatFile = Path.Combine(Dir, "BarghWidget.beat");
    static readonly string[] Days = { "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه", "شنبه" };
    readonly List<KeyValuePair<Rectangle, Action>> hits = new List<KeyValuePair<Rectangle, Action>>();
    bool settings, logging, calendar, clockView, guess = true;
    int monthShift;
    DateTime picked, backfilled, beaten, paused;
    int tone; // 0..2 built in, 3 = soundFile
    string soundFile = "";
    bool SignedIn { get { return File.Exists(TokenFile); } }

    readonly NotifyIcon tray = new NotifyIcon();
    readonly Timer clock = new Timer { Interval = 1000 };
    readonly ContextMenuStrip menu = new ContextMenuStrip { RightToLeft = RightToLeft.Yes };
    readonly HashSet<int> warn = new HashSet<int> { 15 };
    readonly HashSet<string> fired = new HashSet<string>();
    List<Outage> items = new List<Outage>();
    string error;
    DateTime updated, nextFetch;
    bool busy, sound = true, dragging, native;
    Point drag;
    float k = 1;

    public Widget()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual; Text = "برق من";
        using (var g = CreateGraphics()) k = g.DpiX / 96f;
        Size = new Size((int)(320 * k), (int)(480 * k));
        var a = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(a.Right - Width - 14, a.Bottom - Height - 14);
        LoadConfig();
        Toast.Moved = SaveConfig;
        History.Load();
        CheckPowerCut();
        Beat();
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerMode;
        menu.Items.Add("نمایش", null, (s, e) => Show());
        menu.Items.Add("خروج", null, (s, e) => Close());
        ContextMenuStrip = menu;

        var icon = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(icon)) Ui.Bolt(g, Ui.Amber, 2, 2, 1.2f);
        tray.Icon = Icon.FromHandle(icon.GetHicon()); tray.Text = Text; tray.Visible = true; tray.ContextMenuStrip = menu;
        tray.DoubleClick += (s, e) => { Show(); Activate(); };
        tray.BalloonTipClosed += (s, e) => Sound.Stop();
        tray.BalloonTipClicked += (s, e) => Sound.Stop();
        FormClosed += (s, e) =>
        {
            SystemEvents.SessionEnding -= OnSessionEnding; SystemEvents.PowerModeChanged -= OnPowerMode;
            EndBeat(); SaveConfig(); tray.Dispose();
        };

        clock.Tick += (s, e) => Tick();
        clock.Start();
        Shown += (s, e) => Tick();
    }

    protected override void OnLoad(EventArgs e) { base.OnLoad(e); Ui.RoundWindow(this); }

    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();

    // the file survived and the PC has booted since: ask the Windows log why it went off
    void CheckPowerCut()
    {
        try
        {
            if (!File.Exists(BeatFile)) return;
            var last = File.GetLastWriteTime(BeatFile);
            var boot = DateTime.Now.AddMilliseconds(-(double)GetTickCount64());
            if (boot > last && LostPower(last)) History.AddLocal(last, boot);
        }
        catch { }
    }

    // The first thing logged after the last heartbeat must be "rebooted without a clean shutdown" (41),
    // not a normal shutdown (13), with no blue screen and no held power button
    static bool LostPower(DateTime since)
    {
        var query = new EventLogQuery("System", PathType.LogName,
            "*[System[((EventID=41 and Provider[@Name='Microsoft-Windows-Kernel-Power']) or (EventID=13 and Provider[@Name='Microsoft-Windows-Kernel-General'])) and TimeCreated[@SystemTime>'"
            + since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']]]");
        using (var reader = new EventLogReader(query))
        using (var e = reader.ReadEvent() as EventLogRecord)
        {
            if (e == null || e.Id != 41) return false;
            var fields = new EventLogPropertySelector(new[] {
                "Event/EventData/Data[@Name='BugcheckCode']",
                "Event/EventData/Data[@Name='PowerButtonTimestamp']" });
            return e.GetPropertyValues(fields).All(v => Convert.ToUInt64(v) == 0);
        }
    }

    void Beat()
    {
        var now = DateTime.Now;
        if (now < paused || (now - beaten).Duration().TotalSeconds < 15) return;
        try
        {
            if (!File.Exists(BeatFile)) File.WriteAllBytes(BeatFile, new byte[0]);
            File.SetLastWriteTime(BeatFile, now);
            beaten = now;
        }
        catch { }
    }

    void EndBeat()
    {
        try { File.Delete(BeatFile); beaten = DateTime.MinValue; }
        catch { }
    }

    // normal shutdown, restart or sign-out is not a power cut
    void OnSessionEnding(object sender, SessionEndingEventArgs e) { paused = DateTime.Now.AddMinutes(2); EndBeat(); }

    void OnPowerMode(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) { paused = DateTime.MaxValue; EndBeat(); }
        else if (e.Mode == PowerModes.Resume) paused = DateTime.MinValue;
    }

    void LoadConfig()
    {
        try
        {
            var p = File.ReadAllText(CfgFile).Split(';');
            warn.Clear();
            foreach (var m in p[0].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) warn.Add(int.Parse(m));
            if (p.Length > 6)
            {
                var t = p[6].Split(',');
                tone = int.Parse(t[0]); native = t.Length > 1 && t[1] == "1";
                if (t.Length > 3) Toast.At = new Point(int.Parse(t[2]), int.Parse(t[3]));
            }
            if (p.Length > 7) soundFile = string.Join(";", p.Skip(7));
            sound = p[1] == "1"; TopMost = p[2] == "1"; guess = p.Length < 6 || p[5] == "1";
            var at = new Point(int.Parse(p[3]), int.Parse(p[4]));
            var wa = Screen.FromPoint(at).WorkingArea;
            if (wa.Contains(at)) Location = new Point(Math.Min(at.X, wa.Right - Width), Math.Min(at.Y, wa.Bottom - Height));
        }
        catch { }
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (key.GetValue("BarghWidget") != null) key.SetValue("BarghWidget", "\"" + Application.ExecutablePath + "\"");
    }

    void SaveConfig()
    {
        try { File.WriteAllText(CfgFile, string.Join(",", warn) + ";" + (sound ? 1 : 0) + ";" + (TopMost ? 1 : 0) + ";" + Left + ";" + Top + ";" + (guess ? 1 : 0) + ";" + tone + "," + (native ? 1 : 0) + (Toast.At == null ? "" : "," + Toast.At.Value.X + "," + Toast.At.Value.Y) + ";" + soundFile); }
        catch { }
    }

    static string Lead(int m) { return m < 60 ? m + " دقیقه" : (m / 60) + " ساعت"; }

    void Btn(Graphics g, int x, int y, int w, int h, string label, bool on, Action click, float px = 14)
    {
        var r = new Rectangle(x, y, w, h);
        using (var p = Ui.Round(r, 10))
        using (var b = new SolidBrush(on ? Ui.Amber : Ui.Line)) g.FillPath(b, p);
        Ui.Text(g, label, px, on ? Ui.Bg : Color.White, r, StringAlignment.Center, true);
        hits.Add(new KeyValuePair<Rectangle, Action>(r, click));
    }

    static readonly string[] Months = { "فروردین", "اردیبهشت", "خرداد", "تیر", "مرداد", "شهریور", "مهر", "آبان", "آذر", "دی", "بهمن", "اسفند" };
    static string Hours(Outage o) { return o.Start.ToString("HH:mm") + " تا " + o.End.ToString("HH:mm"); }

    // predict only when enabled and there is no official outage to show
    bool Predicting { get { return guess && !items.Any(o => o.End > DateTime.Now); } }
    Outage Guess(DateTime day) { return Predicting ? History.Predict(day) : null; }

    // official outages, or else the predicted pattern for the coming week
    List<Outage> Upcoming(DateTime now)
    {
        var guesses = Enumerable.Range(0, 7).Select(i => Guess(now.Date.AddDays(i))).Where(p => p != null);
        return items.Concat(guesses).Where(o => o.End > now).OrderBy(o => o.Start).ToList();
    }

    static void Fill(Graphics g, Color c, Rectangle r, int radius)
    {
        using (var path = Ui.Round(r, radius))
        using (var b = new SolidBrush(c)) g.FillPath(b, path);
    }

    static void Dot(Graphics g, Color c, int x, int y, int size)
    {
        using (var b = new SolidBrush(c)) g.FillEllipse(b, x, y, size, size);
    }

    // month / hour switch on top, quiet back button at the bottom
    void Tabs(Graphics g)
    {
        Fill(g, Panel, new Rectangle(16, 56, 288, 30), 15);
        Fill(g, Ui.Line, new Rectangle(clockView ? 19 : 160, 59, 141, 24), 12);
        Ui.Text(g, "ماه", 13, clockView ? Ui.Muted : Color.White, new Rectangle(160, 56, 141, 30), StringAlignment.Center, !clockView);
        Ui.Text(g, "ساعت", 13, clockView ? Color.White : Ui.Muted, new Rectangle(19, 56, 141, 30), StringAlignment.Center, clockView);
        hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(160, 56, 144, 30), () => clockView = false));
        hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(16, 56, 144, 30), () => clockView = true));
        Btn(g, 100, 432, 120, 34, "بازگشت", false, () => calendar = false, 13);
    }

    // round month arrow; dir 1 points right, -1 points left
    void Arrow(Graphics g, int x, int y, int dir, Action click)
    {
        Dot(g, Ui.Line, x, y, 28);
        using (var pen = new Pen(Color.White, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLines(pen, new[] { new Point(x + 14 - 3 * dir, y + 8), new Point(x + 14 + 3 * dir, y + 14), new Point(x + 14 - 3 * dir, y + 20) });
        hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(x, y, 28, 28), click));
    }

    void PaintCalendar(Graphics g)
    {
        Tabs(g);
        if (clockView) { PaintClock(g); return; }
        var pc = new PersianCalendar();
        var shown = pc.AddMonths(DateTime.Today, monthShift);
        var first = shown.AddDays(1 - pc.GetDayOfMonth(shown));
        int days = pc.GetDaysInMonth(pc.GetYear(first), pc.GetMonth(first)), bad = 0, good = 0;

        Fill(g, Panel, new Rectangle(16, 94, 288, 242), 16);
        Ui.Text(g, Months[pc.GetMonth(first) - 1] + " " + pc.GetYear(first), 16, Color.White, new Rectangle(76, 100, 168, 28), StringAlignment.Center, true);
        Arrow(g, 266, 100, 1, () => monthShift--);
        Arrow(g, 26, 100, -1, () => monthShift++);
        var week = new[] { "ش", "ی", "د", "س", "چ", "پ", "ج" };
        for (int c = 0; c < 7; c++) Ui.Text(g, week[c], 11, Ui.Muted, new Rectangle(262 - c * 40, 132, 36, 18), StringAlignment.Center);

        for (int d = 0; d < days; d++)
        {
            var date = first.AddDays(d);
            int slot = ((int)first.DayOfWeek + 1) % 7 + d;
            var cell = new Rectangle(266 - slot % 7 * 40, 153 + slot / 7 * 30, 28, 28);
            bool has = History.Has(date), free = !has && History.Seen.Contains(date), today = date == DateTime.Today;
            if (has) bad++; else if (free) good++;
            if (has || free) Dot(g, has ? Ui.Coral : Color.FromArgb(34, 104, 86), cell.X, cell.Y, 28);
            if (date == picked || today)
                using (var pen = new Pen(date == picked ? Color.White : Ui.Amber, 2)) g.DrawEllipse(pen, cell);
            var ink = has ? Ui.Bg : today ? Ui.Amber : free || date > DateTime.Today ? Color.White : Color.FromArgb(108, 115, 142);
            Ui.Text(g, (d + 1).ToString(), 13, ink, cell, StringAlignment.Center, has || today);
            if (date >= DateTime.Today && Guess(date) != null) Dot(g, Ui.Blue, cell.X + 12, cell.Bottom - 6, 4);
            var when = date;
            hits.Add(new KeyValuePair<Rectangle, Action>(cell, () => picked = when));
        }

        var list = History.Records.Where(o => o.Start.Date == picked).OrderBy(o => o.Start).ToList();
        // an automatic record that overlaps an official one is the same outage
        list.RemoveAll(o => o.Title == History.Local && list.Any(x => x.Title != History.Local && x.Start < o.End && o.Start < x.End));
        var p = picked >= DateTime.Today ? Guess(picked) : null;
        var info = list.Count > 0 ? "قطعی " + string.Join("، ", list.Select(Hours))
            : p != null ? "پیش‌بینی " + p.Chance + "٪: " + Hours(p)
            : Predicting && History.Quiet && picked >= DateTime.Today ? "۷ روز قطعی نبوده، پیش‌بینی متوقف است"
            : History.Seen.Contains(picked) ? "بدون قطعی" : "اطلاعاتی ثبت نشده";
        var tone = list.Count > 0 ? Ui.Coral : p != null ? Ui.Blue : History.Seen.Contains(picked) ? Ui.Mint : Ui.Muted;
        Fill(g, Panel, new Rectangle(16, 344, 288, 56), 14);
        Fill(g, tone, new Rectangle(292, 354, 4, 36), 2);
        Ui.Text(g, Days[(int)picked.DayOfWeek] + " " + pc.GetDayOfMonth(picked) + " " + Months[pc.GetMonth(picked) - 1], 14, Color.White, new Rectangle(24, 349, 260, 24), StringAlignment.Near, true);
        Ui.Text(g, info, 12, tone, new Rectangle(24, 373, 260, 22), StringAlignment.Near);

        Dot(g, Ui.Coral, 284, 411, 8);
        Ui.Text(g, bad + " روز با قطعی", 12, Ui.Muted, new Rectangle(160, 405, 118, 20), StringAlignment.Near);
        Dot(g, Ui.Mint, 142, 411, 8);
        Ui.Text(g, good + " روز بدون قطعی", 12, Ui.Muted, new Rectangle(16, 405, 120, 20), StringAlignment.Near);
    }

    static void Arc(Graphics g, Color c, int radius, int width, double fromHour, double hours)
    {
        using (var pen = new Pen(c, width))
            g.DrawArc(pen, 160 - radius, 218 - radius, radius * 2, radius * 2, (float)(fromHour * 15 - 90), (float)(hours * 15));
    }

    // 24h dial: outer ring = the last 7 days, inner ring = tomorrow (announced, otherwise predicted)
    void PaintClock(Graphics g)
    {
        var now = DateTime.Now;
        for (int h = 0; h < 24; h++)
        {
            int days = Enumerable.Range(0, 7).Count(i =>
            {
                var from = now.Date.AddDays(-i).AddHours(h);
                return History.Records.Any(r => r.Start <= now && r.Start < from.AddHours(1) && r.End > from);
            });
            Arc(g, days == 0 ? Ui.Line : days == 1 ? Ui.Amber : Ui.Coral, 108, 24, h + .06, .88);
            if (h % 3 == 0)
            {
                var a = h * Math.PI / 12;
                Ui.Text(g, h.ToString(), 11, Ui.Muted, new Rectangle(148 + (int)(82 * Math.Sin(a)), 210 - (int)(82 * Math.Cos(a)), 24, 16), StringAlignment.Center);
            }
        }

        var tomorrow = now.Date.AddDays(1);
        var next = items.Where(o => o.Start.Date == tomorrow).ToList();
        bool announced = next.Count > 0;
        var predicted = announced ? null : Guess(tomorrow);
        if (predicted != null) next.Add(predicted);
        var color = announced ? Color.White : Ui.Blue;

        Arc(g, Ui.Line, 62, 10, 0, 24);
        foreach (var o in next) Arc(g, color, 62, 10, o.Start.TimeOfDay.TotalHours, (o.End - o.Start).TotalHours);

        Ui.Text(g, "فردا", 16, Color.White, new Rectangle(110, 192, 100, 24), StringAlignment.Center, true);
        Ui.Text(g, next.Count > 0 ? Hours(next[0]) : "—", 13, next.Count > 0 ? color : Ui.Muted, new Rectangle(108, 220, 104, 22), StringAlignment.Center);

        var status = announced ? "فردا: قطعی اعلام شده (حلقه‌ی سفید)"
            : predicted != null ? "فردا: پیش‌بینی " + predicted.Chance + "٪ (حلقه‌ی آبی)"
            : !guess ? "پیش‌بینی خاموش است"
            : !Predicting ? "قطعی اعلام‌شده داریم، پیش‌بینی نمی‌کنم"
            : "برای فردا پیش‌بینی ندارم";
        Ui.Text(g, status, 13, Color.White, new Rectangle(10, 350, 300, 24), StringAlignment.Center, true);
        Ui.Text(g, "زرد: ۱ روز قطعی   قرمز: ۲ روز یا بیشتر", 11, Ui.Muted, new Rectangle(10, 380, 300, 20), StringAlignment.Center);
        Ui.Text(g, "حلقه‌ی بیرونی: ۷ روز گذشته", 11, Ui.Muted, new Rectangle(10, 400, 300, 20), StringAlignment.Center);
    }

    void PaintLogin(Graphics g)
    {
        Ui.Bolt(g, Ui.Amber, 100, 78, 5);
        Ui.Text(g, "برای دیدن قطعی‌ها وارد شوید", 16, Color.White, new Rectangle(10, 222, 300, 30), StringAlignment.Center, true);
        Ui.Text(g, logging ? "در پنجره‌ای که باز شد وارد شوید" : error ?? "با شماره موبایل و کد پیامکی", 12,
            error != null && !logging ? Ui.Coral : Ui.Muted, new Rectangle(10, 256, 300, 24), StringAlignment.Center);
        Btn(g, 40, 300, 240, 56, logging ? "منتظر ورود..." : "ورود به برق من", true, DoLogin, 18);
    }

    static readonly Color Panel = Color.FromArgb(32, 37, 58);

    // one settings line: label on the right, switch on the left, the whole line is clickable
    void Switch(Graphics g, int y, string label, bool on, Action click)
    {
        Ui.Text(g, label, 14, Color.White, new Rectangle(80, y, 212, 34), StringAlignment.Near);
        var track = new Rectangle(30, y + 6, 40, 22);
        using (var path = Ui.Round(track, 11))
        using (var b = new SolidBrush(on ? Ui.Mint : Color.FromArgb(72, 79, 108))) g.FillPath(b, path);
        // right-to-left switch: the knob moves left when on
        using (var b = new SolidBrush(on ? Color.White : Ui.Muted)) g.FillEllipse(b, on ? track.X + 3 : track.Right - 19, track.Y + 3, 16, 16);
        hits.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(16, y, 288, 34), click));
    }

    void PaintSettings(Graphics g)
    {
        Ui.Text(g, "چقدر قبل از قطعی خبر بدهم؟", 13, Ui.Muted, new Rectangle(16, 58, 288, 22), StringAlignment.Near);
        var leads = new[] { 5, 10, 15, 30, 45, 60, 120 };
        for (int i = 0; i < leads.Length; i++)
        {
            int m = leads[i];
            // four chips on the first line, three wider ones on the second, right to left
            var x = i < 4 ? 238 - i * 74 : 214 - (i - 4) * 99;
            Btn(g, x, i < 4 ? 86 : 128, i < 4 ? 66 : 90, 34, Lead(m), warn.Contains(m), () => { if (!warn.Remove(m)) warn.Add(m); SaveConfig(); }, 12);
        }

        using (var path = Ui.Round(new Rectangle(16, 172, 288, 170), 14))
        using (var b = new SolidBrush(Panel)) g.FillPath(b, path);
        using (var pen = new Pen(Ui.Line))
            for (int y = 206; y < 342; y += 34) g.DrawLine(pen, 30, y, 290, y);
        Switch(g, 172, "پیش‌بینی قطعی", guess, () => { guess = !guess; SaveConfig(); });
        Switch(g, 206, "اجرا با ویندوز", Startup, ToggleStartup);
        Switch(g, 240, "همیشه روی پنجره‌ها", TopMost, () => { TopMost = !TopMost; SaveConfig(); });
        Switch(g, 274, "صدای هشدار", sound, () => { sound = !sound; if (!sound) Sound.Stop(); SaveConfig(); });
        Switch(g, 308, "نوتیف ویندوز", native, () => { native = !native; SaveConfig(); });

        var tones = new[] { "ملایم", "زنگ", "کم‌برق", "دلخواه..." };
        for (int i = 0; i < tones.Length; i++)
        {
            int n = i;
            Btn(g, 238 - i * 74, 348, 66, 32, tones[i], tone == n, () => PickTone(n), 12);
        }

        Btn(g, 164, 386, 140, 34, "آزمایش هشدار", false, () => Alert("قطعی برق نزدیک است", "این یک هشدار آزمایشی است", true), 13);
        Btn(g, 16, 386, 140, 34, "خروج از حساب", false, SignOut, 13);
        Btn(g, 16, 428, 288, 40, "بازگشت", true, () => { Sound.Stop(); Toast.CloseTest(); settings = false; });
    }

    // choosing a tone also plays it
    void PickTone(int n)
    {
        if (n == 3)
            using (var dialog = new OpenFileDialog { Filter = "فایل صدا (wav, mp3)|*.wav;*.mp3" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                soundFile = dialog.FileName;
            }
        tone = n; SaveConfig();
        Sound.Play(tone, soundFile);
    }

    async void DoLogin()
    {
        if (logging) return;
        logging = true; error = null; Invalidate();
        try
        {
            var token = await Login.Run();
            if (token == null) error = "ورود کامل نشد، دوباره تلاش کنید";
            else
            {
                File.WriteAllBytes(TokenFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
                nextFetch = DateTime.MinValue;
            }
        }
        catch (Exception ex) { error = ex.Message; }
        logging = false; Invalidate();
    }

    void SignOut()
    {
        File.Delete(TokenFile); items = new List<Outage>(); updated = DateTime.MinValue; error = null; settings = false;
    }

    void Expired() { File.Delete(TokenFile); error = "دوباره وارد شوید"; }

    bool Startup { get { using (var key = Registry.CurrentUser.OpenSubKey(RunKey)) return key.GetValue("BarghWidget") != null; } }

    void ToggleStartup()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (key.GetValue("BarghWidget") == null) key.SetValue("BarghWidget", "\"" + Application.ExecutablePath + "\"");
            else key.DeleteValue("BarghWidget");
    }

    async void Fetch()
    {
        if (busy) return;
        nextFetch = DateTime.Now.AddMinutes(30);
        string token;
        try { token = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser)); }
        catch { Invalidate(); return; }
        busy = true; Invalidate();
        try
        {
            var today = DateTime.Today;
            items = await Task.Run(() => Api.Load(token, today, today.AddDays(5)));
            updated = DateTime.Now; error = null;
            History.Records.RemoveAll(o => o.Start.Date > today);
            History.Merge(items, today, today);
            if (backfilled != today)
                try
                {
                    var past = await Task.Run(() => Api.Load(token, today.AddDays(-35), today.AddDays(-1)));
                    if (past.Count > 0) History.Merge(past, past[0].Start.Date, today.AddDays(-1));
                    backfilled = today;
                }
                catch { }
        }
        catch (WebException ex)
        {
            var r = ex.Response as HttpWebResponse;
            var code = r == null ? 0 : (int)r.StatusCode;
            if (code == 401 || code == 561) Expired(); else error = "ارتباط برقرار نشد، دوباره تلاش می‌کنم";
            nextFetch = DateTime.Now.AddSeconds(20);
        }
        catch (UnauthorizedAccessException) { Expired(); }
        catch (Exception ex) { error = ex.Message; nextFetch = DateTime.Now.AddMinutes(2); }
        busy = false; Invalidate();
    }

    void Alert(string title, string body, bool stay = false)
    {
        if (native) tray.ShowBalloonTip(5000, Ui.Fa(title), Ui.Fa(body), ToolTipIcon.Warning);
        else new Toast(title, body, stay).Show();
        if (sound) Sound.Play(tone, soundFile);
    }

    void Tick()
    {
        var now = DateTime.Now;
        Beat();
        if (now >= nextFetch) Fetch();
        var watch = items.ToList();
        var today = Guess(now.Date);
        if (today != null) watch.Add(today);
        foreach (var o in watch.Where(x => x.Start > now))
        {
            var left = (o.Start - now).TotalMinutes;
            var due = warn.Where(m => left <= m && !fired.Contains(o.Start.Ticks + o.Title + m)).ToList();
            if (due.Count == 0) continue;
            foreach (var m in due) fired.Add(o.Start.Ticks + o.Title + m);
            Alert(o.Guess ? "احتمال قطعی برق" : "قطعی برق نزدیک است", (int)Math.Ceiling(left) + " دقیقه دیگر، ساعت " + o.Start.ToString("HH:mm") + " تا " + o.End.ToString("HH:mm"));
        }
        var next = items.FirstOrDefault(x => x.End > now);
        var tip = next == null ? "برق من" : "قطعی: " + next.Start.ToString("HH:mm") + " تا " + next.End.ToString("HH:mm");
        tray.Text = Ui.Fa(tip);
        Invalidate();
    }

    static string Clock(DateTime d) { return d.ToString(d.Minute == 0 ? "%H" : "H:mm", CultureInfo.InvariantCulture); }

    static string Sentence(Outage o, DateTime now)
    {
        var pc = new PersianCalendar();
        var date = Days[(int)o.Start.DayOfWeek] + " " + pc.GetDayOfMonth(o.Start) + " " + Months[pc.GetMonth(o.Start) - 1];
        var hours = "ساعت " + Clock(o.Start) + " تا " + Clock(o.End);
        if (!o.Guess) return date + "، " + hours + " قطع برق";
        var day = o.Start.Date == now.Date ? "امروز" : o.Start.Date == now.Date.AddDays(1) ? "فردا" : date;
        return day + " ممکن است " + hours + " برق برود";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Ui.Begin(e, k);
        hits.Clear();
        var now = DateTime.Now;
        var upcoming = Upcoming(now);
        var n = upcoming.FirstOrDefault();
        bool off = n != null && n.Start <= now, ready = updated != DateTime.MinValue;
        var accent = !ready ? Ui.Muted : n != null ? (n.Guess ? Ui.Amber : Ui.Coral) : Ui.Mint;

        Ui.Bolt(g, accent, 238, 16, 1.1f);
        Ui.Text(g, settings ? "تنظیمات" : calendar ? "تاریخچه قطعی" : "برق من", 18, Color.White, new Rectangle(76, 10, 158, 28), StringAlignment.Near, true);
        Btn(g, 268, 12, 40, 40, "×", false, Hide, 24);
        if (settings) { PaintSettings(g); return; }
        if (calendar) { PaintCalendar(g); return; }
        Btn(g, 230, 428, 78, 40, "تنظیمات", false, () => settings = true, 13);
        Btn(g, 106, 428, 118, 40, "تاریخچه قطعی", false, () => { calendar = true; picked = DateTime.Today; monthShift = 0; }, 13);
        if (!SignedIn) { PaintLogin(g); return; }
        Btn(g, 12, 428, 88, 40, "به‌روزرسانی", false, Fetch, 13);
        Ui.Text(g, busy ? "در حال دریافت..." : ready ? "به‌روزرسانی " + updated.ToString("HH:mm") : "", 11, Ui.Muted, new Rectangle(66, 38, 168, 18), StringAlignment.Near);

        // Gauge: drains as the outage gets closer (24h scale), or as the current outage runs out
        var ring = new Rectangle(75, 70, 170, 170);
        double part = !ready ? 0 : off ? (n.End - now).TotalSeconds / (n.End - n.Start).TotalSeconds
            : n != null ? Math.Min(1, (n.Start - now).TotalHours / 24) : 1;
        using (var pen = new Pen(Ui.Line, 12)) g.DrawEllipse(pen, ring);
        if (part > 0)
            using (var pen = new Pen(accent, 12) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(pen, ring, -90, (float)Math.Max(1, part * 360));

        string big = "...", small = "در انتظار اطلاعات";
        if (n != null)
        {
            var left = (off ? n.End : n.Start) - now;
            big = string.Format("{0:00}:{1:00}:{2:00}", (int)left.TotalHours, left.Minutes, left.Seconds);
            small = n.Guess ? (off ? "تا پایان قطعی احتمالی" : "تا قطعی احتمالی") : off ? "تا وصل شدن برق" : "تا قطعی برق";
        }
        else if (ready) { big = "✓"; small = "قطعی ثبت نشده"; }
        Ui.Text(g, big, n != null ? 30 : 46, Color.White, new Rectangle(80, 118, 160, 50), StringAlignment.Center, true);
        Ui.Text(g, small, 13, accent, new Rectangle(80, 170, 160, 24), StringAlignment.Center);

        // the next outage as a sentence
        if (n != null)
        {
            Fill(g, Panel, new Rectangle(16, 246, 288, 50), 14);
            Ui.Text(g, Sentence(n, now), 13, accent, new Rectangle(20, 250, 280, 24), StringAlignment.Center, true);
            Ui.Text(g, n.Guess ? "پیش‌بینی " + n.Chance + "٪، قطعی نیست" : n.Title, 11, Ui.Muted, new Rectangle(20, 273, 280, 18), StringAlignment.Center);
        }

        int y = 300;
        foreach (var o in upcoming.Skip(1).Take(2))
        {
            using (var pen = new Pen(Ui.Line)) g.DrawLine(pen, 18, y, 302, y);
            using (var b = new SolidBrush(o.Guess ? Ui.Amber : Ui.Coral)) g.FillEllipse(b, 294, y + 13, 8, 8);
            var day = o.Start.Date == now.Date ? "امروز" : o.Start.Date == now.Date.AddDays(1) ? "فردا"
                : Days[(int)o.Start.DayOfWeek] + " " + Api.Jalali(o.Start).Substring(5);
            Ui.Text(g, day, 13, Color.White, new Rectangle(140, y + 5, 146, 22), StringAlignment.Near, true);
            Ui.Text(g, o.Guess ? "پیش‌بینی " + o.Chance + "٪" : o.Title, 11, Ui.Muted, new Rectangle(140, y + 25, 146, 18), StringAlignment.Near);
            Ui.Text(g, o.Start.ToString("HH:mm") + " تا " + o.End.ToString("HH:mm"), 15, Color.White, new Rectangle(16, y + 8, 122, 32), StringAlignment.Far);
            y += 46;
        }

        var foot = error ?? (warn.Count == 0 ? "هشدار خاموش است"
            : "هشدار " + string.Join("، ", warn.OrderByDescending(m => m).Select(Lead)) + " قبل از قطعی");
        Ui.Text(g, foot, 11, error != null ? Ui.Coral : Ui.Muted, new Rectangle(10, 401, 300, 18), StringAlignment.Center);
    }

    Action HitAt(Point at)
    {
        var p = new Point((int)(at.X / k), (int)(at.Y / k));
        return hits.Where(h => h.Key.Contains(p)).Select(h => h.Value).FirstOrDefault();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        var hit = HitAt(e.Location);
        if (hit != null) { hit(); Invalidate(); }
        else { dragging = true; drag = e.Location; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging) Location = new Point(Left + e.X - drag.X, Top + e.Y - drag.Y);
        else Cursor = HitAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragging) { dragging = false; SaveConfig(); }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main()
    {
        bool first;
        using (new System.Threading.Mutex(true, "BarghWidget", out first))
        {
            if (!first) return;
            SetProcessDPIAware();
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            Application.EnableVisualStyles();
            Application.Run(new Widget());
        }
    }
}
