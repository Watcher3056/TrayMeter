// TrayMeter core: readings (CPU, GPU, RAM, disk, network), history, colors, and drawing helpers.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

[assembly: AssemblyTitle("TrayMeter")]
[assembly: AssemblyDescription("CPU, GPU, RAM, disk and network load on the taskbar")]
[assembly: AssemblyProduct("TrayMeter")]
[assembly: AssemblyCompany("Watcher3056")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Max Toka. MIT License.")]
[assembly: AssemblyVersion("1.2.1.0")]
[assembly: AssemblyFileVersion("1.2.1.0")]
[assembly: AssemblyInformationalVersion("1.2.1")]

namespace TrayMeter
{
    enum Look { Bars, Numbers, Tank, Graph }

    // How a tray graph icon says which metric it is.
    enum GraphLabel { None, Letter, Band, Overlay, Glyph, Watermark, LetterNumber }

    // Metric catalogue. Percent metrics have one series; disk and network have two (read/write, down/up).
    static class M
    {
        public const int Cpu = 0, Gpu = 1, Ram = 2, Disk = 3, Net = 4, Count = 5;
        public static readonly string[] Short = { "CPU", "GPU", "RAM", "DISK", "NET" };
        public static readonly string[] Letter = { "C", "G", "R", "D", "N" };
        public static readonly string[] Id = { "Cpu", "Gpu", "Ram", "Disk", "Net" };
        public static readonly string[] MenuName = { "CPU — processor", "GPU — graphics", "RAM — memory", "Disk — read & write", "Network — download & upload" };
        public static readonly string[] Unit = { "%", "%", "%", "MB/s", "Mbit/s" };
        public static bool IsRate(int m) { return m >= Disk; }
        public static int Series(int m) { return IsRate(m) ? 2 : 1; }
    }

    // ---------------------------------------------------------------- native

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                         ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    }

    static class Pdh
    {
        public const uint FMT = 0x200 | 0x8000; // PDH_FMT_DOUBLE | PDH_FMT_NOCAP100
        public const uint MORE_DATA = 0x800007D2;

        [StructLayout(LayoutKind.Explicit)]
        public struct Value { [FieldOffset(0)] public uint CStatus; [FieldOffset(8)] public double Double; }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhOpenQuery(string src, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")] public static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint fmt, out uint type, out Value value);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint fmt, ref uint size, out uint count, IntPtr buffer);
    }

    // ---------------------------------------------------------------- readings

    sealed class Metrics
    {
        IntPtr query, cpuC, gpuC, diskR, diskW, netIn, netOut;
        public float Cpu, Gpu, Ram;                  // %
        public float DiskRead, DiskWrite;            // MB/s
        public float NetDown, NetUp;                 // Mbit/s
        public double RamUsedGb, RamTotalGb;
        public bool HasGpu;

        public Metrics()
        {
            if (Pdh.PdhOpenQuery(null, IntPtr.Zero, out query) != 0) { query = IntPtr.Zero; return; }
            cpuC = Add(@"\Processor Information(_Total)\% Processor Utility");      // same number as Task Manager
            if (cpuC == IntPtr.Zero) cpuC = Add(@"\Processor(_Total)\% Processor Time");
            gpuC = Add(@"\GPU Engine(*)\Utilization Percentage");
            HasGpu = gpuC != IntPtr.Zero;
            diskR = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            diskW = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            netIn = Add(@"\Network Interface(*)\Bytes Received/sec");
            netOut = Add(@"\Network Interface(*)\Bytes Sent/sec");
            Pdh.PdhCollectQueryData(query);
        }

        IntPtr Add(string path)
        {
            IntPtr c;
            return Pdh.PdhAddEnglishCounter(query, path, IntPtr.Zero, out c) == 0 ? c : IntPtr.Zero;
        }

        public void Sample()
        {
            if (query != IntPtr.Zero && Pdh.PdhCollectQueryData(query) == 0)
            {
                double v;
                if (Single(cpuC, out v)) Cpu = Pct(v);
                if (HasGpu && GpuBusiestEngine(out v)) Gpu = Pct(v);
                if (Single(diskR, out v)) DiskRead = (float)(v / 1048576.0);
                if (Single(diskW, out v)) DiskWrite = (float)(v / 1048576.0);
                if (Sum(netIn, out v)) NetDown = (float)(v * 8 / 1e6);
                if (Sum(netOut, out v)) NetUp = (float)(v * 8 / 1e6);
            }
            var ms = new Native.MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (Native.GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0)
            {
                ulong used = ms.ullTotalPhys - ms.ullAvailPhys;
                RamTotalGb = ms.ullTotalPhys / 1073741824.0;
                RamUsedGb = used / 1073741824.0;
                Ram = Pct(100.0 * used / ms.ullTotalPhys);
            }
        }

        static bool Single(IntPtr c, out double v)
        {
            v = 0;
            if (c == IntPtr.Zero) return false;
            uint type; Pdh.Value x;
            if (Pdh.PdhGetFormattedCounterValue(c, Pdh.FMT, out type, out x) != 0 || x.CStatus > 1) return false;
            v = x.Double;
            return true;
        }

        static bool Sum(IntPtr c, out double total)
        {
            double s = 0;
            bool ok = ForEach(c, delegate(string name, double x) { s += x; });
            total = s;
            return ok;
        }

        // GPU load the way Task Manager counts it: add up all processes per engine,
        // then take the busiest engine (3D, video decode, copy...) across all adapters.
        // Also fills GpuByPid: each program's busiest engine (Task Manager's per-process GPU %).
        public readonly Dictionary<int, double> GpuByPid = new Dictionary<int, double>();

        bool GpuBusiestEngine(out double result)
        {
            var engines = new Dictionary<string, double>();
            var byPid = new Dictionary<int, double>();
            bool ok = ForEach(gpuC, delegate(string name, double x)
            {
                int k = name.IndexOf("_luid_", StringComparison.Ordinal);
                string key = k >= 0 ? name.Substring(k) : name;
                double sum;
                engines.TryGetValue(key, out sum);
                engines[key] = sum + x;
                int pid;
                if (k > 4 && name.StartsWith("pid_", StringComparison.Ordinal) && int.TryParse(name.Substring(4, k - 4), out pid))
                {
                    double cur;
                    byPid.TryGetValue(pid, out cur);
                    if (x > cur) byPid[pid] = x;
                }
            });
            if (ok)
            {
                GpuByPid.Clear();
                foreach (var kv in byPid) GpuByPid[kv.Key] = kv.Value;
            }
            result = 0;
            foreach (double x in engines.Values) if (x > result) result = x;
            return ok;
        }

        // Every instance of a wildcard counter.
        static bool ForEach(IntPtr c, Action<string, double> each)
        {
            if (c == IntPtr.Zero) return false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size = 0, count;
                uint r = Pdh.PdhGetFormattedCounterArray(c, Pdh.FMT, ref size, out count, IntPtr.Zero);
                if (r != Pdh.MORE_DATA) return false;
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    r = Pdh.PdhGetFormattedCounterArray(c, Pdh.FMT, ref size, out count, buf);
                    if (r == Pdh.MORE_DATA) continue;
                    if (r != 0) return false;
                    int valid = 0;
                    for (int i = 0; i < count; i++)
                    {
                        // PDH_FMT_COUNTERVALUE_ITEM_W: name ptr @0, status @8, double @16, 24 bytes (x86 and x64)
                        IntPtr item = new IntPtr(buf.ToInt64() + i * 24L);
                        if ((uint)Marshal.ReadInt32(item, 8) > 1) continue;
                        double val = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                        each(Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", val);
                        valid++;
                    }
                    return valid > 0;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return false;
        }

        static float Pct(double v) { return (float)Math.Max(0, Math.Min(100, v)); }
    }

    // ---------------------------------------------------------------- history

    sealed class History
    {
        public const int Len = 64;
        public readonly float[][][] H = new float[M.Count][][];   // [metric][series][sample], ring buffer
        public readonly float[][] Now = new float[M.Count][];
        public readonly float[] Scale = new float[M.Count];       // graph top: 100 for %, auto for rates
        public int Newest;
        public double RamUsedGb, RamTotalGb;
        public bool HasGpu = true;

        public History()
        {
            for (int m = 0; m < M.Count; m++)
            {
                H[m] = new float[M.Series(m)][];
                for (int s = 0; s < H[m].Length; s++) H[m][s] = new float[Len];
                Now[m] = new float[M.Series(m)];
                Scale[m] = M.IsRate(m) ? 1f : 100f;
            }
        }

        public void Push(Metrics x)
        {
            Newest = (Newest + 1) % Len;
            Set(M.Cpu, x.Cpu, 0);
            Set(M.Gpu, x.Gpu, 0);
            Set(M.Ram, x.Ram, 0);
            Set(M.Disk, x.DiskRead, x.DiskWrite);
            Set(M.Net, x.NetDown, x.NetUp);
            RamUsedGb = x.RamUsedGb;
            RamTotalGb = x.RamTotalGb;
            HasGpu = x.HasGpu;
            UpdateScales();
        }

        public void Set(int m, float a, float b)
        {
            Now[m][0] = a; H[m][0][Newest] = a;
            if (M.Series(m) > 1) { Now[m][1] = b; H[m][1][Newest] = b; }
        }

        // Rates have no 100%: scale to the busiest moment on screen, rounded to 1-2-5.
        public void UpdateScales()
        {
            for (int m = 0; m < M.Count; m++)
            {
                if (!M.IsRate(m)) continue;
                float top = 1f;
                foreach (var series in H[m]) foreach (float v in series) if (v > top) top = v;
                double p = Math.Pow(10, Math.Floor(Math.Log10(top)));
                double nice = 10 * p;
                foreach (double f in new[] { 1.0, 2.0, 5.0, 10.0 }) if (f * p >= top) { nice = f * p; break; }
                Scale[m] = (float)nice;
            }
        }

        public bool Hot(int m) { return !M.IsRate(m) && Now[m][0] >= Theme.HotAt; }

        // 0..100: how full a bar or tile is.
        public float Level(int m)
        {
            if (!M.IsRate(m)) return Now[m][0];
            return Math.Min(100f, 100f * Math.Max(Now[m][0], Now[m][1]) / Scale[m]);
        }

        // The one number an icon shows.
        public string Main(int m)
        {
            if (m == M.Gpu && !HasGpu) return "–";
            return M.IsRate(m) ? Fmt.Rate(Now[m][0] + Now[m][1]) : ((int)Math.Round(Now[m][0])).ToString();
        }

        public string Tooltip(bool[] on)
        {
            var lines = new List<string>();
            if (on[M.Cpu]) lines.Add("CPU " + Main(M.Cpu) + "%");
            if (on[M.Gpu]) lines.Add(HasGpu ? "GPU " + Main(M.Gpu) + "%" : "GPU n/a");
            if (on[M.Ram]) lines.Add(string.Format(CultureInfo.InvariantCulture, "RAM {0}% · {1:0.0} / {2:0} GB", Main(M.Ram), RamUsedGb, RamTotalGb));
            if (on[M.Disk]) lines.Add("Disk: read " + Fmt.Rate(Now[M.Disk][0]) + ", write " + Fmt.Rate(Now[M.Disk][1]) + " MB/s");
            if (on[M.Net]) lines.Add("Network: ↓ " + Fmt.Rate(Now[M.Net][0]) + "  ↑ " + Fmt.Rate(Now[M.Net][1]) + " Mbit/s");
            return string.Join("\n", lines.ToArray());
        }

        // Plausible fake data for the style preview.
        public static History Demo()
        {
            var h = new History();
            var rnd = new Random(5);
            for (int i = 0; i < Len; i++)
            {
                h.Newest = i;
                float r = (float)rnd.NextDouble();
                h.Set(M.Cpu, Clamp(22 + 14 * (float)Math.Sin(i * 0.7) + r * 12), 0);
                h.Set(M.Gpu, Clamp(64 + 9 * (float)Math.Sin(i * 0.3) + r * 6), 0);
                h.Set(M.Ram, 51 + r, 0);
                h.Set(M.Disk, i % 17 < 4 ? 60 + r * 90 : r * 2, i % 11 < 2 ? 18 + r * 12 : r);
                h.Set(M.Net, 4 + 22 * Math.Abs((float)Math.Sin(i * 0.2)) + r * 5, 0.6f + r);
            }
            h.Set(M.Cpu, 23, 0); h.Set(M.Gpu, 67, 0); h.Set(M.Ram, 52, 0);
            h.Set(M.Disk, 12.4f, 0.4f); h.Set(M.Net, 18.6f, 1.2f);
            h.RamUsedGb = 29.1; h.RamTotalGb = 56;
            h.UpdateScales();
            return h;
        }

        static float Clamp(float v) { return Math.Max(1, Math.Min(99, v)); }
    }

    static class Fmt
    {
        public static string Rate(float v)
        {
            if (v < 0.05f) return "0";
            if (v < 10f) return v.ToString("0.0", CultureInfo.InvariantCulture);
            if (v < 10000f) return ((int)Math.Round(v)).ToString();
            return (v / 1000f).ToString("0", CultureInfo.InvariantCulture) + "k";
        }
    }

    // ---------------------------------------------------------------- colors

    sealed class Theme
    {
        public readonly bool Light;
        public readonly Color[] Metric;   // CPU, GPU, RAM, DISK, NET
        public readonly Color Hot, Track, Second, Ink;
        public const float HotAt = 90f;

        public Theme(bool light)
        {
            Light = light;
            if (light)
            {
                Metric = new[] { Color.FromArgb(0, 103, 192), Color.FromArgb(16, 124, 16), Color.FromArgb(135, 60, 205),
                                 Color.FromArgb(170, 104, 0), Color.FromArgb(196, 43, 108) };
                Hot = Color.FromArgb(209, 52, 56);
                Track = Color.FromArgb(40, 0, 0, 0);
                Second = Color.FromArgb(60, 60, 60);
                Ink = Color.FromArgb(25, 25, 25);
            }
            else
            {
                Metric = new[] { Color.FromArgb(76, 194, 255), Color.FromArgb(108, 203, 95), Color.FromArgb(196, 146, 255),
                                 Color.FromArgb(255, 188, 66), Color.FromArgb(255, 122, 168) };
                Hot = Color.FromArgb(255, 99, 99);
                Track = Color.FromArgb(55, 255, 255, 255);
                Second = Color.FromArgb(235, 235, 235);
                Ink = Color.White;
            }
        }

        public Color Tint(int m, bool hot) { return hot ? Hot : Metric[m]; }

        public static bool TaskbarIsLight() { return ReadDword("SystemUsesLightTheme") == 1; }
        public static bool AppsAreLight() { return ReadDword("AppsUseLightTheme") != 0; }

        static int ReadDword(string name)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue(name);
                    return v is int ? (int)v : 0;
                }
            }
            catch { return 0; }
        }
    }

    // ---------------------------------------------------------------- drawing

    static class Painter
    {
        static FontFamily family;
        static FontStyle familyStyle = FontStyle.Bold;
        public static string FontName { get { return Family.Name; } }

        static FontFamily Family
        {
            get
            {
                if (family != null) return family;
                foreach (string n in new[] { "Bahnschrift SemiBold Condensed", "Bahnschrift SemiBold SemiConden", "Bahnschrift" })
                {
                    try { family = new FontFamily(n); familyStyle = n == "Bahnschrift" ? FontStyle.Bold : FontStyle.Regular; return family; }
                    catch (ArgumentException) { }
                }
                family = new FontFamily("Segoe UI");
                familyStyle = FontStyle.Bold;
                return family;
            }
        }

        public static Bitmap Canvas(int w, int h, out Graphics g)
        {
            var b = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
            g = Graphics.FromImage(b);
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            return b;
        }

        // Text outlines are built once per string and reused (numbers repeat a lot).
        static readonly Dictionary<string, KeyValuePair<GraphicsPath, RectangleF>> textCache = new Dictionary<string, KeyValuePair<GraphicsPath, RectangleF>>();

        static GraphicsPath RawText(string text, out RectangleF bounds)
        {
            KeyValuePair<GraphicsPath, RectangleF> e;
            if (!textCache.TryGetValue(text, out e))
            {
                if (textCache.Count > 600) { foreach (var v in textCache.Values) v.Key.Dispose(); textCache.Clear(); }
                var gp = new GraphicsPath(FillMode.Winding); // variable fonts have overlapping outlines
                gp.AddString(text, Family, (int)familyStyle, 100f, PointF.Empty, StringFormat.GenericTypographic);
                e = new KeyValuePair<GraphicsPath, RectangleF>(gp, gp.GetBounds());
                textCache[text] = e;
            }
            bounds = e.Value;
            return (GraphicsPath)e.Key.Clone();
        }

        // Text centered on (cx, cy), scaled to fill boxH exactly; squeezed sideways when too wide.
        public static GraphicsPath TextShape(string text, float cx, float cy, float boxW, float boxH)
        {
            RectangleF b;
            var gp = RawText(text, out b);
            if (b.Width <= 0 || b.Height <= 0) return gp;
            float sy = boxH / b.Height, sx = sy;
            if (b.Width * sx > boxW) sx = boxW / b.Width;
            using (var mtx = new Matrix())
            {
                mtx.Translate(cx, cy);
                mtx.Scale(sx, sy);
                mtx.Translate(-(b.X + b.Width / 2f), -(b.Y + b.Height / 2f));
                gp.Transform(mtx);
            }
            return gp;
        }

        // Left-aligned text whose height is exactly capH; squeezed sideways if wider than maxW.
        public static GraphicsPath TextLeft(string text, float x, float top, float capH, float maxW, out float width)
        {
            RectangleF b;
            var gp = RawText(text, out b);
            width = 0;
            if (b.Width <= 0 || b.Height <= 0) return gp;
            float sy = capH / b.Height, sx = sy;
            if (maxW > 0 && b.Width * sx > maxW) sx = maxW / b.Width;
            using (var mtx = new Matrix())
            {
                mtx.Translate(x, top);
                mtx.Scale(sx, sy);
                mtx.Translate(-b.X, -b.Y);
                gp.Transform(mtx);
            }
            width = b.Width * sx;
            return gp;
        }

        public static float Text(Graphics g, string text, float x, float top, float capH, float maxW, Color c)
        {
            float w;
            using (var p = TextLeft(text, x, top, capH, maxW, out w))
            using (var b = new SolidBrush(c))
                g.FillPath(b, p);
            return w;
        }

        public static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var gp = new GraphicsPath();
            float d = Math.Max(0.1f, rad * 2);
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        // Text with a dark halo, readable over any part of a graph.
        static void Outlined(Graphics g, GraphicsPath p, Color fill, int s)
        {
            using (var pen = new Pen(Color.FromArgb(175, 0, 0, 0), Math.Max(1.5f, s / 9f)) { LineJoin = LineJoin.Round })
                g.DrawPath(pen, p);
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
        }

        // History as a polyline, newest on the right.
        public static PointF[] Line(float[] series, int newest, int n, float scale, float x, float w, float top, float span)
        {
            var pts = new PointF[n];
            for (int j = 0; j < n; j++)
            {
                int idx = ((newest - (n - 1 - j)) % series.Length + series.Length) % series.Length;
                float f = Math.Min(1f, Math.Max(0f, series[idx] / scale));
                pts[j] = new PointF(x + j * w / (n - 1), top + span - f * span);
            }
            return pts;
        }

        public static void Area(Graphics g, PointF[] line, float bottom, Color c)
        {
            var poly = new PointF[line.Length + 2];
            Array.Copy(line, poly, line.Length);
            poly[line.Length] = new PointF(line[line.Length - 1].X + 1, bottom + 1);
            poly[line.Length + 1] = new PointF(line[0].X - 1, bottom + 1);
            using (var b = new SolidBrush(c)) g.FillPolygon(b, poly);
        }

        public static void Stroke(Graphics g, PointF[] line, Color c, float width)
        {
            using (var pen = new Pen(c, width) { LineJoin = LineJoin.Round }) g.DrawLines(pen, line);
        }

        // Small marker before a rate value: R / W for disk, ▼ / ▲ for network. Returns its width.
        public static float Marker(Graphics g, int m, int s, float x, float top, float capH, Color c)
        {
            if (m == M.Disk) return Text(g, s == 0 ? "R" : "W", x, top + capH * 0.25f, capH * 0.75f, capH, c);
            float sz = capH * 0.62f, cy = top + capH / 2f;
            PointF[] tri = s == 0
                ? new[] { new PointF(x, cy - sz * 0.38f), new PointF(x + sz, cy - sz * 0.38f), new PointF(x + sz / 2f, cy + sz * 0.42f) }
                : new[] { new PointF(x, cy + sz * 0.38f), new PointF(x + sz, cy + sz * 0.38f), new PointF(x + sz / 2f, cy - sz * 0.42f) };
            using (var b = new SolidBrush(c)) g.FillPolygon(b, tri);
            return sz;
        }

        // Tiny hardware pictograms: chip, video card, memory stick, drive, up/down arrows.
        static void HardwareGlyph(Graphics g, int m, RectangleF box, int s)
        {
            using (var p = new GraphicsPath())
            {
                if (m == M.Cpu)
                {
                    p.AddRectangle(new RectangleF(0.24f, 0.24f, 0.52f, 0.52f));
                    p.AddRectangle(new RectangleF(0.42f, 0.42f, 0.16f, 0.16f));
                    foreach (float k in new[] { 0.36f, 0.64f })
                    {
                        p.StartFigure(); p.AddLine(k, 0.06f, k, 0.24f);
                        p.StartFigure(); p.AddLine(k, 0.76f, k, 0.94f);
                        p.StartFigure(); p.AddLine(0.06f, k, 0.24f, k);
                        p.StartFigure(); p.AddLine(0.76f, k, 0.94f, k);
                    }
                }
                else if (m == M.Gpu)
                {
                    p.AddRectangle(new RectangleF(0.18f, 0.22f, 0.76f, 0.50f));
                    p.AddEllipse(0.46f, 0.30f, 0.34f, 0.34f);
                    p.StartFigure(); p.AddLine(0.06f, 0.12f, 0.06f, 0.88f);
                    p.StartFigure(); p.AddLine(0.30f, 0.86f, 0.70f, 0.86f);
                }
                else if (m == M.Ram)
                {
                    p.AddRectangle(new RectangleF(0.06f, 0.26f, 0.88f, 0.36f));
                    p.AddRectangle(new RectangleF(0.18f, 0.36f, 0.16f, 0.14f));
                    p.AddRectangle(new RectangleF(0.42f, 0.36f, 0.16f, 0.14f));
                    p.AddRectangle(new RectangleF(0.66f, 0.36f, 0.16f, 0.14f));
                    for (float x = 0.16f; x < 0.9f; x += 0.17f) { p.StartFigure(); p.AddLine(x, 0.62f, x, 0.76f); }
                }
                else if (m == M.Disk)
                {
                    p.AddRectangle(new RectangleF(0.10f, 0.24f, 0.80f, 0.52f));
                    p.StartFigure(); p.AddLine(0.22f, 0.60f, 0.52f, 0.60f);
                    p.AddEllipse(0.66f, 0.54f, 0.12f, 0.12f);
                }
                else
                {
                    p.StartFigure(); p.AddLine(0.32f, 0.12f, 0.32f, 0.86f);
                    p.StartFigure(); p.AddLines(new[] { new PointF(0.16f, 0.68f), new PointF(0.32f, 0.86f), new PointF(0.48f, 0.68f) });
                    p.StartFigure(); p.AddLine(0.68f, 0.86f, 0.68f, 0.12f);
                    p.StartFigure(); p.AddLines(new[] { new PointF(0.52f, 0.30f), new PointF(0.68f, 0.12f), new PointF(0.84f, 0.30f) });
                }
                using (var mtx = new Matrix())
                {
                    mtx.Translate(box.X, box.Y);
                    mtx.Scale(box.Width, box.Height);
                    p.Transform(mtx);
                }
                float w = Math.Max(1f, s / 22f);
                using (var o = new Pen(Color.FromArgb(185, 0, 0, 0), w + Math.Max(1.5f, s / 13f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawPath(o, p);
                using (var f = new Pen(Color.White, w) { LineJoin = LineJoin.Round })
                    g.DrawPath(f, p);
            }
        }

        // ----- tray icons

        // 1 icon: one bar per metric.
        public static Bitmap Bars(int s, History h, bool[] on, Theme t)
        {
            var list = new List<int>();
            for (int m = 0; m < M.Count; m++) if (on[m]) list.Add(m);
            if (list.Count == 0) list.Add(M.Cpu);
            Graphics g; var bmp = Canvas(s, s, out g);
            using (g)
            {
                g.SmoothingMode = SmoothingMode.None;
                g.PixelOffsetMode = PixelOffsetMode.None;
                int n = list.Count;
                int gap = Math.Max(1, (int)Math.Round(s / (n > 3 ? 16.0 : 12.0)));
                int bw = (s - (n - 1) * gap) / n;
                int x0 = (s - (n * bw + (n - 1) * gap)) / 2;
                int top = Math.Max(1, s / 16), hh = s - 2 * top;
                for (int i = 0; i < n; i++)
                {
                    int m = list[i], x = x0 + i * (bw + gap);
                    float lv = h.Level(m);
                    using (var tb = new SolidBrush(t.Track)) g.FillRectangle(tb, x, top, bw, hh);
                    int fh = (int)Math.Round(lv / 100f * hh);
                    if (fh == 0 && lv >= 1) fh = 1;
                    using (var fb = new SolidBrush(t.Tint(m, h.Hot(m)))) g.FillRectangle(fb, x, top + hh - fh, bw, fh);
                }
            }
            return bmp;
        }

        public static Bitmap Number(int s, int m, History h, Theme t)
        {
            Graphics g; var bmp = Canvas(s, s, out g);
            using (g)
            using (var p = TextShape(h.Main(m), s / 2f, s / 2f, s, s * 0.74f))
            using (var b = new SolidBrush(t.Tint(m, h.Hot(m))))
                g.FillPath(b, p);
            return bmp;
        }

        public static Bitmap Tank(int s, int m, History h, Theme t)
        {
            Graphics g; var bmp = Canvas(s, s, out g);
            using (g)
            {
                Color c = t.Tint(m, h.Hot(m));
                using (var tile = Rounded(new RectangleF(0.5f, 0.5f, s - 1f, s - 1f), s * 0.2f))
                {
                    using (var tb = new SolidBrush(Color.FromArgb(t.Light ? 70 : 85, c))) g.FillPath(tb, tile);
                    g.SetClip(tile);
                    float fh = h.Level(m) / 100f * s;
                    using (var fb = new SolidBrush(c)) g.FillRectangle(fb, 0, s - fh, s, fh);
                    g.ResetClip();
                }
                using (var p = TextShape(h.Main(m), s / 2f, s / 2f, s * 0.86f, s * 0.58f))
                    Outlined(g, p, Color.White, s);
            }
            return bmp;
        }

        public static Bitmap Graph(int s, int m, History h, Theme t, GraphLabel lbl)
        {
            Graphics g; var bmp = Canvas(s, s, out g);
            using (g)
            {
                Color c = t.Tint(m, h.Hot(m));
                bool band = lbl == GraphLabel.Band || lbl == GraphLabel.LetterNumber;
                float bandH = band ? (float)Math.Round(s * 0.40f) : 0f;
                using (var tile = Rounded(new RectangleF(0.5f, 0.5f, s - 1f, s - 1f), s * 0.15f))
                {
                    using (var tb = new SolidBrush(Color.FromArgb(t.Light ? 30 : 40, t.Metric[m]))) g.FillPath(tb, tile);
                    g.SetClip(tile);
                    if (band)
                        using (var bb = new SolidBrush(t.Light ? Color.FromArgb(45, t.Metric[m]) : Color.FromArgb(90, 0, 0, 0)))
                            g.FillRectangle(bb, 0, 0, s, bandH);

                    float top = bandH + 1f, span = s - 1f - top;
                    PointF[] l0 = Line(h.H[m][0], h.Newest, s, h.Scale[m], 0, s - 1f, top, span);
                    Area(g, l0, s, Color.FromArgb(120, c));
                    if (lbl == GraphLabel.Watermark)
                        using (var p = TextShape(M.Short[m], s / 2f, s * 0.5f, s * 0.84f, s * 0.36f))
                        using (var wb = new SolidBrush(Color.FromArgb(t.Light ? 130 : 150, t.Ink)))
                            g.FillPath(wb, p);
                    Stroke(g, l0, c, Math.Max(1f, s / 16f));
                    if (M.IsRate(m))
                        Stroke(g, Line(h.H[m][1], h.Newest, s, h.Scale[m], 0, s - 1f, top, span), Color.FromArgb(210, t.Second), Math.Max(1f, s / 22f));

                    switch (lbl)
                    {
                        case GraphLabel.Letter:
                            using (var p = TextShape(M.Letter[m], s * 0.24f, s * 0.27f, s * 0.4f, s * 0.36f)) Outlined(g, p, Color.White, s);
                            break;
                        case GraphLabel.Overlay:
                            using (var p = TextShape(M.Short[m], s * 0.5f, s * 0.24f, s * 0.84f, s * 0.28f)) Outlined(g, p, Color.White, s);
                            break;
                        case GraphLabel.Band:
                            using (var p = TextShape(M.Short[m], s / 2f, bandH / 2f + 0.5f, s * 0.84f, bandH * 0.76f))
                            using (var b = new SolidBrush(t.Ink)) g.FillPath(b, p);
                            break;
                        case GraphLabel.LetterNumber:
                            using (var p = TextShape(M.Letter[m], s * 0.2f, bandH / 2f + 0.5f, s * 0.3f, bandH * 0.76f))
                            using (var b = new SolidBrush(t.Metric[m])) g.FillPath(b, p);
                            using (var p = TextShape(h.Main(m), s * 0.66f, bandH / 2f + 0.5f, s * 0.6f, bandH * 0.76f))
                            using (var b = new SolidBrush(t.Ink)) g.FillPath(b, p);
                            break;
                        case GraphLabel.Glyph:
                            HardwareGlyph(g, m, new RectangleF(s * 0.05f, s * 0.05f, s * 0.5f, s * 0.5f), s);
                            break;
                    }
                    g.ResetClip();
                    using (var fp = new Pen(Color.FromArgb(150, t.Metric[m]), 1f)) g.DrawPath(fp, tile);
                }
            }
            return bmp;
        }
    }
}
