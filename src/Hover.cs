// TrayMeter: "who uses it most" — top 3 programs per metric, shown in a card when hovering a graph.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace TrayMeter
{
    struct Top { public string Name; public double Value; public string Text; }

    // Per-program numbers. NtQuerySystemInformation gives every process's cumulative CPU time,
    // I/O bytes and private memory. Cumulative counters make smoothing free: (now - 5 s ago) / 5 s
    // IS the 5-second average, so programs are read only every 5 s, and every second while a
    // top-3 card is open. GPU per program comes from the counters Metrics reads anyway.
    sealed class ProcStats
    {
        [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int cls, uint reserved);

        sealed class P { public string Image; public long Cpu, Io, Ws; }
        sealed class Snap { public long Stamp; public Dictionary<int, P> Procs; }

        const double WindowSec = 5.0;
        readonly List<Snap> snaps = new List<Snap>();                                    // oldest first
        readonly List<KeyValuePair<long, Dictionary<int, double>>> gpuSnaps = new List<KeyValuePair<long, Dictionary<int, double>>>();
        readonly int cores = Environment.ProcessorCount;
        readonly Dictionary<string, double>[] cache = new Dictionary<string, double>[M.Count];
        readonly Dictionary<string, int> pidOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> friendly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, string> imageOf = new Dictionary<int, string>();
        long lastNet;
        public bool Ready { get { return snaps.Count >= 2; } }

        static double Secs(long ticks) { return ticks / (double)Stopwatch.Frequency; }

        // Every tick. live: someone may be looking at a top-3 right now (card open, tray tooltip hovered).
        public void Sample(Dictionary<int, double> gpuByPid, bool live)
        {
            if (IntPtr.Size != 8) return;               // the offsets in Read() are for 64-bit Windows
            long stamp = Stopwatch.GetTimestamp();
            if (gpuByPid != null)
            {
                gpuSnaps.Add(new KeyValuePair<long, Dictionary<int, double>>(stamp, new Dictionary<int, double>(gpuByPid)));
                while (gpuSnaps.Count > 1 && Secs(stamp - gpuSnaps[0].Key) > WindowSec + 0.5) gpuSnaps.RemoveAt(0);
            }
            if (snaps.Count > 0 && Secs(stamp - snaps[snaps.Count - 1].Stamp) < (live ? 0.9 : WindowSec - 0.1)) return;
            Dictionary<int, P> now = Read();
            if (now == null) return;
            snaps.Add(new Snap { Stamp = stamp, Procs = now });
            // keep the newest snapshot that is at least 5 s old as the baseline, drop older ones
            while (snaps.Count > 2 && Secs(stamp - snaps[1].Stamp) >= WindowSec) snaps.RemoveAt(0);
            var images = new Dictionary<int, string>();
            pidOf.Clear();
            foreach (var kv in now)
            {
                images[kv.Key] = kv.Value.Image;
                if (!pidOf.ContainsKey(kv.Value.Image)) pidOf[kv.Value.Image] = kv.Key;
            }
            imageOf = images;
            for (int m = 0; m < M.Count; m++) cache[m] = null;
        }

        Dictionary<string, double> Values(int m)
        {
            if (m == M.Net)
            {
                // connections are counted on demand, at most once a second
                long t = Stopwatch.GetTimestamp();
                if (cache[m] == null || Secs(t - lastNet) > 1) { cache[m] = Connections(); lastNet = t; }
                return cache[m];
            }
            if (cache[m] != null) return cache[m];
            var res = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (snaps.Count == 0) return cache[m] = res;
            Snap last = snaps[snaps.Count - 1];
            if (m == M.Ram)
            {
                foreach (var kv in last.Procs) if (kv.Key != 0) Add(res, kv.Value.Image, kv.Value.Ws / 1073741824.0);
            }
            else if (m == M.Cpu || m == M.Disk)
            {
                foreach (var kv in last.Procs)
                {
                    if (kv.Key == 0) continue;                                   // idle
                    // baseline: the oldest snapshot in the window that already had this process
                    for (int i = 0; i < snaps.Count - 1; i++)
                    {
                        P old;
                        if (!snaps[i].Procs.TryGetValue(kv.Key, out old) || old.Image != kv.Value.Image) continue;
                        double secs = Secs(last.Stamp - snaps[i].Stamp);
                        if (secs < 0.5) break;
                        if (m == M.Cpu) Add(res, kv.Value.Image, (kv.Value.Cpu - old.Cpu) / (secs * 1e7 * cores) * 100.0);
                        else Add(res, kv.Value.Image, (kv.Value.Io - old.Io) / secs / 1048576.0);
                        break;
                    }
                }
            }
            else if (m == M.Gpu && gpuSnaps.Count > 0)
            {
                // GPU % is instantaneous: average the samples of the last 5 s (a missing sample counts as 0)
                foreach (var snap in gpuSnaps)
                    foreach (var kv in snap.Value)
                    {
                        string img;
                        if (imageOf.TryGetValue(kv.Key, out img)) Add(res, img, kv.Value / gpuSnaps.Count);
                    }
            }
            return cache[m] = res;
        }

        static void Add(Dictionary<string, double> d, string key, double v)
        {
            double cur;
            d.TryGetValue(key, out cur);
            d[key] = cur + v;
        }

        Dictionary<int, P> Read()
        {
            int size = 1 << 20;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    int ret;
                    int status = NtQuerySystemInformation(5 /* SystemProcessInformation */, buf, size, out ret);
                    if (status == unchecked((int)0xC0000004)) { size = Math.Max(size * 2, ret + 65536); continue; }
                    if (status != 0) return null;
                    var res = new Dictionary<int, P>();
                    long off = 0;
                    while (true)
                    {
                        IntPtr p = new IntPtr(buf.ToInt64() + off);
                        int next = Marshal.ReadInt32(p, 0x00);
                        int pid = (int)Marshal.ReadIntPtr(p, 0x50).ToInt64();
                        int nameLen = (ushort)Marshal.ReadInt16(p, 0x38);
                        IntPtr namePtr = Marshal.ReadIntPtr(p, 0x40);
                        string name = pid == 0 ? "Idle" : nameLen > 0 && namePtr != IntPtr.Zero ? Marshal.PtrToStringUni(namePtr, nameLen / 2) : "System";
                        res[pid] = new P
                        {
                            Image = name,
                            Cpu = Marshal.ReadInt64(p, 0x28) + Marshal.ReadInt64(p, 0x30),   // user + kernel time
                            Ws = Marshal.ReadInt64(p, 0x08),                                   // private working set (Task Manager "Memory")
                            Io = Marshal.ReadInt64(p, 0xE8) + Marshal.ReadInt64(p, 0xF0)       // read + write bytes
                        };
                        if (next == 0) break;
                        off += next;
                    }
                    return res;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }

        // Network: Windows only gives per-program speed to admins, so count open connections instead.
        Dictionary<string, double> Connections()
        {
            var byPid = new Dictionary<int, int>();
            CountTcp(2, 24, byPid);
            CountTcp(23, 56, byPid);
            var res = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byPid)
            {
                string img;
                if (imageOf.TryGetValue(kv.Key, out img)) Add(res, img, kv.Value);
            }
            return res;
        }

        static void CountTcp(int af, int rowSize, Dictionary<int, int> byPid)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, 5 /* OWNER_PID_ALL */, 0);
            if (size <= 0) return;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, af, 5, 0) != 0) return;
                int n = Marshal.ReadInt32(buf);
                for (int i = 0; i < n; i++)
                {
                    IntPtr row = new IntPtr(buf.ToInt64() + 4 + (long)i * rowSize);
                    int state, pid;
                    bool local;
                    if (af == 2)
                    {
                        state = Marshal.ReadInt32(row, 0);
                        int remote = Marshal.ReadInt32(row, 12);
                        pid = Marshal.ReadInt32(row, 20);
                        local = remote == 0 || (remote & 0xFF) == 127;
                    }
                    else
                    {
                        state = Marshal.ReadInt32(row, 48);
                        pid = Marshal.ReadInt32(row, 52);
                        local = true;
                        for (int b = 0; b < 15; b++) if (Marshal.ReadByte(row, 24 + b) != 0) { local = false; break; }
                    }
                    if (state != 5 /* ESTABLISHED */ || local) continue;
                    int c;
                    byPid.TryGetValue(pid, out c);
                    byPid[pid] = c + 1;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public List<Top> Top3(int m)
        {
            var list = new List<Top>();
            Dictionary<string, double> src = Values(m);
            if (src == null) return list;
            double floor = m == M.Ram ? 0.001 : m == M.Net ? 0.5 : m == M.Disk ? 0.01 : 0.1;
            var items = new List<KeyValuePair<string, double>>(src);
            items.Sort(delegate(KeyValuePair<string, double> a, KeyValuePair<string, double> b) { int r = b.Value.CompareTo(a.Value); return r != 0 ? r : string.CompareOrdinal(a.Key, b.Key); });
            foreach (var kv in items)
            {
                if (list.Count == 3 || kv.Value < floor) break;
                if (kv.Key == "Idle") continue;
                list.Add(new Top { Name = Friendly(kv.Key), Value = kv.Value, Text = Format(m, kv.Value) });
            }
            return list;
        }

        public static string Format(int m, double v)
        {
            var c = CultureInfo.InvariantCulture;
            switch (m)
            {
                case M.Ram: return v >= 1 ? v.ToString("0.0", c) + " GB" : (v * 1024).ToString("0", c) + " MB";
                case M.Disk: return Fmt.Rate((float)v) + " MB/s";
                case M.Net: return ((int)Math.Round(v)) + " conn.";
                default: return (v < 10 ? v.ToString("0.0", c) : v.ToString("0", c)) + "%";
            }
        }

        // "chrome.exe" -> "Google Chrome" (from the file's description), cached.
        string Friendly(string image)
        {
            string name;
            if (friendly.TryGetValue(image, out name)) return name;
            switch (image.ToLowerInvariant())
            {
                case "system": name = "System"; break;
                case "svchost.exe": name = "Windows services"; break;
                case "memory compression": name = "Memory compression"; break;
                case "registry": name = "Registry"; break;
                case "explorer.exe": name = "File Explorer"; break;
                case "dwm.exe": name = "Desktop Window Manager"; break;
            }
            if (name == null)
            {
                int pid;
                if (pidOf.TryGetValue(image, out pid))
                {
                    IntPtr h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            var sb = new StringBuilder(1024);
                            int len = sb.Capacity;
                            if (QueryFullProcessImageName(h, 0, sb, ref len))
                            {
                                string d = FileVersionInfo.GetVersionInfo(sb.ToString()).FileDescription;
                                if (!string.IsNullOrWhiteSpace(d) && d.Length <= 40) name = d.Trim();
                            }
                        }
                        catch { }
                        finally { CloseHandle(h); }
                    }
                }
            }
            if (name == null) name = image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? image.Substring(0, image.Length - 4) : image;
            friendly[image] = name;
            return name;
        }

        public static string HeaderFor(int m)
        {
            switch (m)
            {
                case M.Cpu: return "CPU — top programs";
                case M.Gpu: return "GPU — top programs";
                case M.Ram: return "RAM — top programs";
                case M.Disk: return "DISK — top readers & writers";
                default: return "NET — most connections";
            }
        }

        // Plain text for tray tooltips (Windows allows 127 characters there).
        public string TrayText(int m, string hint)
        {
            var sb = new StringBuilder(HeaderFor(m));
            foreach (var t in Top3(m)) sb.Append("\n").Append(Cut(t.Name, 22)).Append(" — ").Append(t.Text);
            sb.Append("\n").Append(hint);
            return sb.ToString();
        }

        public string TrayTextAll(bool[] on, string hint)
        {
            var sb = new StringBuilder("Top programs:");
            for (int m = 0; m < M.Count; m++)
            {
                if (!on[m]) continue;
                var top = Top3(m);
                sb.Append("\n").Append(M.Short[m]).Append(": ");
                sb.Append(top.Count > 0 ? Cut(top[0].Name, 16) + " " + top[0].Text : "—");
            }
            sb.Append("\n").Append(hint);
            return sb.ToString();
        }

        static string Cut(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }
    }

    // One row of the card while it animates: position (in rows), opacity and value glide to their targets.
    sealed class RowAnim
    {
        public string Name;
        public double Value, Target;
        public float Y, TargetY, Alpha, TargetAlpha;
    }

    static class HoverPainter
    {
        public const int Rows = 3;

        public static Bitmap Draw(float k, int m, List<RowAnim> rows, bool ready, string hint, Theme t)
        {
            int w = (int)Math.Round(280 * k), pad = (int)Math.Round(12 * k);
            float headH = 22 * k, rowH = 24 * k;
            string[] hintLines = hint.Split('\n');
            float hintH = hintLines.Length * 15 * k + 8 * k;
            int h = (int)Math.Round(pad + headH + Rows * rowH + hintH + pad * 0.6f);   // fixed height: the card never jumps
            Graphics g; var bmp = Painter.Canvas(w, h, out g);
            using (g)
            using (var headF = new Font("Segoe UI Semibold", 12.5f * k, GraphicsUnit.Pixel))
            using (var rowF = new Font("Segoe UI", 12.5f * k, GraphicsUnit.Pixel))
            using (var valF = new Font("Segoe UI Semibold", 12.5f * k, GraphicsUnit.Pixel))
            using (var hintF = new Font("Segoe UI", 11f * k, GraphicsUnit.Pixel))
            using (var nameFmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var valFmt = new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap })
            {
                bool light = t.Light;
                Color bg = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(38, 38, 40);
                Color ink = light ? Color.FromArgb(25, 25, 25) : Color.FromArgb(240, 240, 240);
                Color dim = light ? Color.FromArgb(110, 110, 110) : Color.FromArgb(160, 160, 165);
                Color c = t.Metric[m];
                using (var path = Painter.Rounded(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8 * k))
                {
                    using (var b = new SolidBrush(bg)) g.FillPath(b, path);
                    using (var p = new Pen(light ? Color.FromArgb(220, 220, 220) : Color.FromArgb(70, 70, 74), 1f)) g.DrawPath(p, path);
                }
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float y = pad;
                using (var dot = new SolidBrush(c)) g.FillEllipse(dot, pad, y + 5 * k, 8 * k, 8 * k);
                using (var b = new SolidBrush(ink)) g.DrawString(ProcStats.HeaderFor(m), headF, b, pad + 13 * k, y - 1 * k);
                y += headH;

                float listTop = y;
                if (rows.Count == 0)
                    using (var b = new SolidBrush(dim))
                        g.DrawString(ready ? "Nothing notable right now" : "Collecting data…", rowF, b, pad, y + 2 * k);

                // bars: % for CPU/GPU, otherwise relative to the biggest value on the card
                double max = 1e-9;
                foreach (var r in rows) if (r.Value > max) max = r.Value;
                g.SetClip(new RectangleF(0, listTop, w, Rows * rowH));
                // Draw lower/falling rows first; a row climbing the ranking slides over the one it passes.
                var order = new List<RowAnim>(rows);
                order.Sort(delegate(RowAnim p, RowAnim q)
                {
                    int rp = p.TargetY < p.Y - 0.01f ? 1 : 0, rq = q.TargetY < q.Y - 0.01f ? 1 : 0;
                    return rp != rq ? rp.CompareTo(rq) : q.Y.CompareTo(p.Y);
                });
                foreach (var r in order)
                {
                    int a = (int)Math.Round(255 * Math.Max(0f, Math.Min(1f, r.Alpha)));
                    if (a <= 2) continue;
                    float ry = listTop + r.Y * rowH, valW = 78 * k;
                    var rowBox = new RectangleF(pad - 4 * k, ry - 2 * k, w - 2 * pad + 8 * k, rowH);
                    using (var rb = new SolidBrush(Color.FromArgb(a, bg))) g.FillRectangle(rb, rowBox);
                    if (r.TargetY < r.Y - 0.01f)
                        using (var hl = new SolidBrush(Color.FromArgb(a * 22 / 255, c))) g.FillRectangle(hl, rowBox);
                    using (var b = new SolidBrush(Color.FromArgb(a, ink)))
                    {
                        g.DrawString(r.Name, rowF, b, new RectangleF(pad, ry, w - 2 * pad - valW, 17 * k), nameFmt);
                        g.DrawString(ProcStats.Format(m, r.Value), valF, b, new RectangleF(w - pad - valW, ry, valW, 17 * k), valFmt);
                    }
                    float barY = ry + 18.5f * k, barW = w - 2 * pad;
                    double frac = m == M.Cpu || m == M.Gpu ? r.Value / 100.0 : r.Value / max;
                    using (var tb = new SolidBrush(Color.FromArgb(a * (light ? 30 : 45) / 255, c))) g.FillRectangle(tb, pad, barY, barW, 2.5f * k);
                    using (var fb = new SolidBrush(Color.FromArgb(a, c))) g.FillRectangle(fb, pad, barY, (float)(barW * Math.Max(0.02, Math.Min(1, frac))), 2.5f * k);
                }
                g.ResetClip();
                y = listTop + Rows * rowH + 3 * k;
                using (var p = new Pen(light ? Color.FromArgb(225, 225, 225) : Color.FromArgb(62, 62, 66), 1f)) g.DrawLine(p, pad, y, w - pad, y);
                y += 5 * k;
                using (var b = new SolidBrush(dim))
                    foreach (string line in hintLines) { g.DrawString(line, hintF, b, pad, y); y += 15 * k; }
            }
            return bmp;
        }
    }

    // The card itself: a click-through popup above the hovered graph.
    // New data arrives once per tick; between ticks rows glide to their new places (~60 fps, ~0.3 s).
    sealed class HoverCard : LayeredWindow
    {
        readonly ProcStats stats;
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly List<RowAnim> rows = new List<RowAnim>();
        object owner;
        int m = -1;
        Rectangle anchor;
        bool above, visible;
        string hint;
        long lastFrame;

        public HoverCard(ProcStats stats) : base(0x8 | 0x20 /* TOPMOST | TRANSPARENT (click-through) */)
        {
            this.stats = stats;
            anim.Interval = 15;
            anim.Tick += delegate { Step(); };
        }

        public void ShowFor(object owner, int metric, Rectangle anchorScreen, bool showAbove, string hintText)
        {
            bool fresh = !visible || metric != m;
            this.owner = owner;
            m = metric;
            anchor = anchorScreen;
            above = showAbove;
            hint = hintText;
            visible = true;
            if (fresh)
            {
                rows.Clear();
                Retarget(true);
            }
            Place();
        }

        public bool IsShown { get { return visible; } }

        public void HideFor(object who)
        {
            if (!visible || who != owner) return;
            visible = false;
            m = -1;
            anim.Stop();
            rows.Clear();
            PN.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, PN.SWP_HIDEWINDOW | PN.SWP_NOMOVE | PN.SWP_NOSIZE | PN.SWP_NOZORDER | PN.SWP_NOACTIVATE);
        }

        // Once per tick: new smoothed top-3 becomes the target; the animation does the rest.
        public void RefreshCard()
        {
            if (!visible) return;
            Retarget(false);
            lastFrame = clock.ElapsedMilliseconds;
            anim.Start();
        }

        void Retarget(bool instant)
        {
            var tops = stats.Top3(m);
            var seen = new HashSet<string>();
            for (int i = 0; i < tops.Count; i++)
            {
                seen.Add(tops[i].Name);
                RowAnim r = rows.Find(delegate(RowAnim x) { return x.Name == tops[i].Name; });
                if (r == null)
                {
                    r = new RowAnim { Name = tops[i].Name, Value = tops[i].Value, Y = instant ? i : i + 0.5f, Alpha = instant ? 1 : 0 };
                    rows.Add(r);
                }
                r.Target = tops[i].Value;
                r.TargetY = i;
                r.TargetAlpha = 1;
            }
            foreach (var r in rows)
                if (!seen.Contains(r.Name)) { r.TargetAlpha = 0; r.TargetY = Math.Max(r.Y, HoverPainter.Rows - 0.5f); }
        }

        void Step()
        {
            long now = clock.ElapsedMilliseconds;
            float dt = Math.Max(1, now - lastFrame) / 1000f;
            lastFrame = now;
            float f = 1f - (float)Math.Exp(-dt / 0.09f);   // ease-out, ~90% of the way in 0.2 s
            bool moving = false;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                var r = rows[i];
                r.Y += (r.TargetY - r.Y) * f;
                r.Alpha += (r.TargetAlpha - r.Alpha) * f;
                r.Value += (r.Target - r.Value) * f;
                if (r.TargetAlpha == 0 && r.Alpha < 0.03f) { rows.RemoveAt(i); continue; }
                if (Math.Abs(r.TargetY - r.Y) > 0.005f || Math.Abs(r.TargetAlpha - r.Alpha) > 0.01f ||
                    Math.Abs(r.Target - r.Value) > Math.Max(0.005, Math.Abs(r.Target) * 0.002)) moving = true;
                else { r.Y = r.TargetY; r.Alpha = r.TargetAlpha; r.Value = r.Target; }
            }
            Render();
            if (!moving) anim.Stop();
        }

        void Place()
        {
            try
            {
                using (var b = HoverPainter.Draw(k, m, rows, stats.Ready, hint, new Theme(Theme.AppsAreLight())))
                {
                    Rectangle area = Screen.FromRectangle(anchor).Bounds;
                    int gap = R(8 * k);
                    int x = anchor.Left + anchor.Width / 2 - b.Width / 2;
                    x = Math.Max(area.Left + gap, Math.Min(x, area.Right - b.Width - gap));
                    int y = above ? anchor.Top - b.Height - gap : anchor.Bottom + gap;
                    if (y < area.Top) y = anchor.Bottom + gap;
                    if (y + b.Height > area.Bottom) y = anchor.Top - b.Height - gap;
                    X = x; Y = y;
                    Push(b);
                }
                PN.SetWindowPos(Handle, PN.HWND_TOPMOST, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOACTIVATE | PN.SWP_SHOWWINDOW);
            }
            catch { }
        }

        void Render()
        {
            if (!visible) return;
            try
            {
                using (var b = HoverPainter.Draw(k, m, rows, stats.Ready, hint, new Theme(Theme.AppsAreLight()))) Push(b);
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    // Frame dump for the self-check: shows a swap in progress.
    static class HoverDemo
    {
        public static void Frames(string path)
        {
            const float k = 1.75f;
            var theme = new Theme(true);
            var rows = new List<RowAnim>
            {
                new RowAnim { Name = "Browser", Value = 14, Y = 0.5f, Alpha = 1 },
                new RowAnim { Name = "Code editor", Value = 13, Y = 0.5f, Alpha = 1 },
                new RowAnim { Name = "Game", Value = 2.3, Y = 2, Alpha = 1 },
                new RowAnim { Name = "Music player", Value = 1.1, Y = 2.6f, Alpha = 0.35f }
            };
            rows[0].Y = 0.55f; rows[0].TargetY = 1; rows[0].TargetAlpha = 1;   // row 1 sliding down
            rows[1].Y = 0.45f; rows[1].TargetY = 0; rows[1].TargetAlpha = 1;   // row 2 sliding up, over it
            rows[2].TargetY = 2; rows[2].TargetAlpha = 1;
            rows[3].TargetY = 2.5f; rows[3].TargetAlpha = 0;                    // row 4 leaving
            using (var b0 = HoverPainter.Draw(k, M.Cpu, rows, true, TaskbarPanel.Hint, theme)) b0.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}