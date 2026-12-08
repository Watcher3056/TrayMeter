// TrayMeter: the bigger panel on the taskbar, plus the shared layered-window base.
// Left: sits in the free space after the weather widget, shrinks a bit if needed.
// Right: reserves room with invisible tray icons ("slots"), so Windows moves the other icons aside,
//        and the panel is drawn exactly over those slots.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace TrayMeter
{
    enum PanelPlace { Left, Right, Off }   // Off = small icons in the tray instead

    struct Slot { public int M; public Rectangle R; }

    static class PN
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLEND { public byte Op, Flags, Alpha, Format; }

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10,
                          SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80;
        public const uint GW_HWNDNEXT = 2, GW_HWNDPREV = 3;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong32(IntPtr h, int index, int value);

        // Owned windows always stay above their owner (works on 32- and 64-bit Windows).
        public static void SetOwner(IntPtr h, IntPtr owner)
        {
            if (IntPtr.Size == 8) SetWindowLongPtr64(h, -8 /* GWLP_HWNDPARENT */, owner);
            else SetWindowLong32(h, -8, owner.ToInt32());
        }
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);

        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);

        public static Rectangle Rect(IntPtr h)
        {
            RECT r;
            return h != IntPtr.Zero && GetWindowRect(h, out r) ? Rectangle.FromLTRB(r.L, r.T, r.R, r.B) : Rectangle.Empty;
        }

        public static string Class(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, 256);
            return sb.ToString();
        }

        public static Rectangle ToRect(System.Windows.Rect r)
        {
            if (r.IsEmpty || double.IsInfinity(r.Width) || r.Width <= 0 || r.Height <= 0) return Rectangle.Empty;
            return new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
        }
    }

    // Borderless per-pixel-alpha window that never takes focus.
    class LayeredWindow : Form
    {
        protected readonly float k;              // DPI scale (1.75 at 175%)
        protected int X = -32000, Y = -32000, W, H;
        readonly int extraEx;

        public LayeredWindow(int extraExStyle)
        {
            extraEx = extraExStyle;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "TrayMeter";
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            CreateHandle();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style = unchecked((int)0x80000000);                  // WS_POPUP
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | extraEx;    // LAYERED | TOOLWINDOW | NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }     // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            base.WndProc(ref m);
        }

        protected int R(float v) { return (int)Math.Round(v); }

        protected void Push(Bitmap b)
        {
            W = b.Width;
            H = b.Height;
            IntPtr screen = PN.GetDC(IntPtr.Zero), mem = PN.CreateCompatibleDC(screen);
            IntPtr hb = b.GetHbitmap(Color.FromArgb(0)), old = PN.SelectObject(mem, hb);
            try
            {
                var dst = new PN.POINT(X, Y);
                var src = new PN.POINT(0, 0);
                var size = new PN.SIZE(W, H);
                var blend = new PN.BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
                PN.UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                PN.SelectObject(mem, old);
                PN.DeleteObject(hb);
                PN.DeleteDC(mem);
                PN.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        protected Rectangle ScreenRect(Rectangle local) { return new Rectangle(X + local.X, Y + local.Y, local.Width, local.Height); }
    }

    sealed class TaskbarLayout
    {
        public Rectangle Widgets, Start, TrayLeft;
        public int AppsRight;                                          // right edge of the last app button (0: unknown)
        public readonly Rectangle[] Slots = new Rectangle[M.Count];   // where each metric's tray icon sits on the taskbar (empty: not there)
        public int SlotW;
    }

    // Reads where the weather widget, Start button and tray icons are (UI Automation, background thread, every second).
    sealed class TaskbarLocator : IDisposable
    {
        // Our metric icons' tooltips start with "CPU — ", "RAM — "... (tray mode and under the cards alike).
        static int MetricOf(string firstLine)
        {
            for (int m = 0; m < M.Count; m++) if (firstLine.StartsWith(M.Short[m] + " — ", StringComparison.Ordinal)) return m;
            return -1;
        }
        volatile TaskbarLayout layout = new TaskbarLayout();
        readonly System.Threading.Timer timer;
        int busy;

        bool fast, active = true;
        AutomationElement watched;
        StructureChangedEventHandler onChange;
        public TaskbarLocator() { timer = new System.Threading.Timer(delegate { Scan(); }, null, 0, 10000); }
        public bool Active { set { if (value == active) return; active = value; Reschedule(); } }

        // Windows tells us when the taskbar's contents change (icons added, removed, dragged); then we look
        // again. The periodic scan is only a safety net: every 5 s with cards over icons, else every 10 s.
        int Period { get { return fast ? 5000 : 10000; } }
        void Reschedule() { timer.Change(active ? 0 : Timeout.Infinite, active ? Period : Timeout.Infinite); }
        public void Poke() { if (active) timer.Change(200, Period); }

        void Watch(AutomationElement root)
        {
            try { if (watched != null && onChange != null) Automation.RemoveStructureChangedEventHandler(watched, onChange); } catch { }
            onChange = delegate { Poke(); };
            Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, onChange);
            watched = root;
        }
        IntPtr watchedTaskbar;

        // Every second while the panel sits over tray slots (they move when icons come and go), else every 3 s.
        public bool Fast
        {
            set { if (value == fast) return; fast = value; Reschedule(); }
        }

        public TaskbarLayout Layout { get { return layout; } }

        void Scan()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                IntPtr tb = PN.FindWindow("Shell_TrayWnd", null);
                if (tb == IntPtr.Zero) return;
                var root = AutomationElement.FromHandle(tb);
                if (tb != watchedTaskbar) { watchedTaskbar = tb; try { Watch(root); } catch { } }
                // Windows 11 names its parts (WidgetsButton, StartButton, NotifyItemIcon...);
                // on Windows 10 tray and app buttons are plain buttons, so take every button and sort them out.
                var cond = new OrCondition(
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "WidgetsButton"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon"),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon"),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                var cr = new CacheRequest();
                cr.Add(AutomationElement.NameProperty);
                cr.Add(AutomationElement.AutomationIdProperty);
                cr.Add(AutomationElement.ClassNameProperty);
                cr.Add(AutomationElement.BoundingRectangleProperty);
                cr.AutomationElementMode = AutomationElementMode.None;
                var L = new TaskbarLayout();
                var widths = new List<int>();
                using (cr.Activate())
                {
                    foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, cond))
                    {
                        Rectangle r = PN.ToRect(e.Cached.BoundingRectangle);
                        if (r.IsEmpty) continue;
                        string id = e.Cached.AutomationId ?? "", name = e.Cached.Name ?? "", cls = e.Cached.ClassName ?? "";
                        // our metric icons are named "TrayMeter·CPU" etc. (first tooltip line)
                        string first = name.Split('\n')[0];
                        int mi = MetricOf(first);
                        if (mi >= 0) { L.Slots[mi] = r; widths.Add(r.Width); }
                        else if (id == "WidgetsButton") L.Widgets = r;
                        else if (id == "StartButton") L.Start = r;
                        else if (cls == "Taskbar.TaskListButtonAutomationPeer") L.AppsRight = Math.Max(L.AppsRight, r.Right);
                        else if (id == "SystemTrayIcon" || id == "NotifyItemIcon")
                        {
                            if (L.TrayLeft.IsEmpty || r.Left < L.TrayLeft.Left) L.TrayLeft = r;
                            if (id == "NotifyItemIcon") widths.Add(r.Width);
                        }
                    }
                }
                // Windows 10 fallbacks: real child windows still tell where Start, the app buttons and the tray are.
                if (L.Start.IsEmpty) L.Start = PN.Rect(PN.FindWindowEx(tb, IntPtr.Zero, "Start", null));
                if (L.TrayLeft.IsEmpty) L.TrayLeft = PN.Rect(PN.FindWindowEx(tb, IntPtr.Zero, "TrayNotifyWnd", null));
                if (L.AppsRight == 0)
                {
                    IntPtr list = PN.FindWindowEx(PN.FindWindowEx(PN.FindWindowEx(tb, IntPtr.Zero, "ReBarWindow32", null),
                                  IntPtr.Zero, "MSTaskSwWClass", null), IntPtr.Zero, "MSTaskListWClass", null);
                    if (list != IntPtr.Zero)
                        using (cr.Activate())
                            foreach (AutomationElement e in AutomationElement.FromHandle(list).FindAll(TreeScope.Children,
                                     new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
                            {
                                Rectangle r = PN.ToRect(e.Cached.BoundingRectangle);
                                if (!r.IsEmpty) L.AppsRight = Math.Max(L.AppsRight, r.Right);
                            }
                }
                if (widths.Count > 0) { widths.Sort(); L.SlotW = widths[widths.Count / 2]; }
                layout = L;
            }
            catch { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        public void Dispose() { timer.Dispose(); }
    }

    // One card per metric: label, big number (or two rates), history graph behind.
    static class PanelPainter
    {
        const float PctW = 54, RateW = 76, Gap = 4, Hgt = 40;

        static float Base(int m) { return M.IsRate(m) ? RateW : PctW; }

        // Compact: icon-sized cards (label + number), about 30 px each at 100%.
        const float CompactFactor = 0.56f;
        public static int CompactWidth(float k, bool[] on)
        {
            float w = 0; int n = 0;
            for (int m = 0; m < M.Count; m++) if (on[m]) { w += Base(m) * CompactFactor; n++; }
            return (int)Math.Round((w + Math.Max(0, n - 1) * Gap) * k);
        }

        public static int FullWidth(float k, bool[] on)
        {
            float w = 0; int n = 0;
            for (int m = 0; m < M.Count; m++) if (on[m]) { w += Base(m); n++; }
            return (int)Math.Round((w + Math.Max(0, n - 1) * Gap) * k);
        }

        public static Bitmap Draw(float k, int width, int height, History h, bool[] on, Theme t, int hoverM, List<Slot> slots)
        {
            slots.Clear();
            int ch = height;
            float gap = Gap * k, baseSum = 0; int n = 0;
            for (int m = 0; m < M.Count; m++) if (on[m]) { baseSum += Base(m) * k; n++; }
            float factor = n == 0 ? 1 : (width - gap * (n - 1)) / baseSum;
            Graphics g; var bmp = Painter.Canvas(width, ch, out g);
            using (g)
            {
                float x = 0;
                for (int m = 0; m < M.Count; m++)
                {
                    if (!on[m]) continue;
                    float cw = Base(m) * k * factor;
                    CardFit(g, k, m, x, cw, ch, h, t, m == hoverM);
                    slots.Add(new Slot { M = m, R = new Rectangle((int)x, 0, (int)cw, ch) });
                    x += cw + gap;
                }
            }
            return bmp;
        }

        // Right mode: one card exactly over each metric's own tray icon (Windows keeps that room reserved).
        // The whole slot gets an invisible backing so the mouse talks to us, not to the icon underneath.
        public static Bitmap DrawOnSlots(float k, int width, int height, List<Slot> where, History h, Theme t, int hoverM, List<Slot> slots)
        {
            slots.Clear();
            float ch = CardHeight(k, height), y0 = (float)Math.Round((height - ch) / 2f), pad = 2 * k;
            Graphics g; var bmp = Painter.Canvas(width, height, out g);
            using (g)
            {
                foreach (var s in where)
                {
                    using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(b, s.R);
                    g.TranslateTransform(0, y0);
                    CardFit(g, k, s.M, s.R.X + pad, s.R.Width - 2 * pad, ch, h, t, s.M == hoverM);
                    g.ResetTransform();
                    slots.Add(s);
                }
            }
            return bmp;
        }

        // 40 px cards (at 100%) on a 48 px Windows 11 taskbar; a bit smaller on a 40 px Windows 10 one.
        public static float CardHeight(float k, int taskbarHeight) { return Math.Min(Hgt * k, taskbarHeight - 4 * k); }

        // Cards are laid out for 40 px; on a lower taskbar the whole card is scaled down evenly.
        static void CardFit(Graphics g, float k, int m, float x0, float cw, float ch, History h, Theme t, bool hover)
        {
            float design = Hgt * k;
            if (ch >= design - 0.5f) { Card(g, k, m, x0, cw, ch, h, t, hover); return; }
            float s = ch / design;
            var state = g.Save();
            g.TranslateTransform(x0, 0);
            g.ScaleTransform(s, s);
            Card(g, k, m, 0, cw / s, design, h, t, hover);
            g.Restore(state);
        }

        static void Card(Graphics g, float k, int m, float x0, float cw, float ch, History h, Theme t, bool hover)
        {
            if (cw < 46 * k) { NarrowCard(g, k, m, x0, cw, ch, h, t, hover); return; }
            Color c = t.Tint(m, h.Hot(m));
            using (var tile = Painter.Rounded(new RectangleF(x0 + 0.5f, 0.5f, cw - 1f, ch - 1f), 6 * k))
            {
                int a = hover ? 36 : 18;
                using (var bg = new SolidBrush(t.Light ? Color.FromArgb(a, 0, 0, 0) : Color.FromArgb(a, 255, 255, 255)))
                    g.FillPath(bg, tile);
                g.SetClip(tile);
                const int n = 40;
                float top = 4 * k, span = ch - top - 1;
                PointF[] l0 = Painter.Line(h.H[m][0], h.Newest, n, h.Scale[m], x0, cw - 1f, top, span);
                Painter.Area(g, l0, ch, Color.FromArgb(t.Light ? 55 : 65, c));
                Painter.Stroke(g, l0, Color.FromArgb(200, c), Math.Max(1f, 1.3f * k));
                if (M.IsRate(m))
                    Painter.Stroke(g, Painter.Line(h.H[m][1], h.Newest, n, h.Scale[m], x0, cw - 1f, top, span),
                                   Color.FromArgb(170, t.Second), Math.Max(1f, 1.1f * k));
                g.ResetClip();
            }

            float lw = Painter.Text(g, M.Short[m], x0 + 7 * k, 6 * k, 7.5f * k, cw * 0.6f, t.Metric[m]);
            if (!M.IsRate(m))
            {
                float numTop = 18 * k, numH = 15 * k;
                float w = Painter.Text(g, h.Main(m), x0 + 7 * k, numTop, numH, cw - 22 * k, h.Hot(m) ? t.Hot : t.Ink);
                Painter.Text(g, "%", x0 + 7 * k + w + 1.5f * k, numTop + numH - 8.5f * k, 8.5f * k, 10 * k, Color.FromArgb(170, t.Ink));
            }
            else
            {
                Painter.Text(g, M.Unit[m], x0 + 7 * k + lw + 4 * k, 7.5f * k, 6 * k, cw - 18 * k - lw, Color.FromArgb(150, t.Ink));
                float half = (cw - 14 * k) / 2f, top = 20 * k, cap = 12 * k;
                for (int s = 0; s < 2; s++)
                {
                    float hx = x0 + 7 * k + s * half;
                    Color sc = s == 0 ? t.Metric[m] : t.Second;
                    float mw = Painter.Marker(g, m, s, hx, top, cap, sc);
                    Painter.Text(g, Fmt.Rate(h.Now[m][s]), hx + mw + 2 * k, top, cap, half - mw - 5 * k, sc);
                }
            }
        }

        static void Background(Graphics g, float k, int m, float x0, float cw, float ch, History h, Theme t, bool hover)
        {
            Color c = t.Tint(m, h.Hot(m));
            using (var tile = Painter.Rounded(new RectangleF(x0 + 0.5f, 0.5f, cw - 1f, ch - 1f), 6 * k))
            {
                int a = hover ? 36 : 18;
                using (var bg = new SolidBrush(t.Light ? Color.FromArgb(a, 0, 0, 0) : Color.FromArgb(a, 255, 255, 255)))
                    g.FillPath(bg, tile);
                g.SetClip(tile, CombineMode.Intersect);
                const int n = 24;
                float top = 4 * k, span = ch - top - 1;
                PointF[] l0 = Painter.Line(h.H[m][0], h.Newest, n, h.Scale[m], x0, cw - 1f, top, span);
                Painter.Area(g, l0, ch, Color.FromArgb(t.Light ? 55 : 65, c));
                Painter.Stroke(g, l0, Color.FromArgb(200, c), Math.Max(1f, 1.2f * k));
                if (M.IsRate(m))
                    Painter.Stroke(g, Painter.Line(h.H[m][1], h.Newest, n, h.Scale[m], x0, cw - 1f, top, span),
                                   Color.FromArgb(170, t.Second), Math.Max(1f, 1f * k));
                g.ResetClip();
            }
        }

        // Icon-sized card (~30 px wide at 100%): label on top, one big number, or two stacked rates.
        static void NarrowCard(Graphics g, float k, int m, float x0, float cw, float ch, History h, Theme t, bool hover)
        {
            Background(g, k, m, x0, cw, ch, h, t, hover);
            float mx = 4 * k, inner = cw - 2 * mx;
            Painter.Text(g, M.Short[m], x0 + mx, 5 * k, 7 * k, inner, t.Metric[m]);
            if (!M.IsRate(m))
                Painter.Text(g, h.Main(m), x0 + mx, 17 * k, 16 * k, inner, h.Hot(m) ? t.Hot : t.Ink);
            else
                for (int s = 0; s < 2; s++)
                {
                    float top = (s == 0 ? 16 : 28.5f) * k, cap = 9 * k;
                    Color sc = s == 0 ? t.Metric[m] : t.Second;
                    float mw = Painter.Marker(g, m, s, x0 + mx, top, cap, sc);
                    Painter.Text(g, Fmt.Rate(h.Now[m][s]), x0 + mx + mw + 1.5f * k, top, cap, inner - mw - 1.5f * k, sc);
                }
        }
    }

    sealed class TaskbarPanel : LayeredWindow
    {
        public const string Hint = "Click: Task Manager · Right-click: settings";
        readonly ContextMenuStrip menu;
        readonly Action leftClick;
        readonly HoverCard card;
        readonly TaskbarLocator locator = new TaskbarLocator();
        readonly System.Windows.Forms.Timer hoverDelay = new System.Windows.Forms.Timer();
        readonly List<Slot> slots = new List<Slot>();
        History hist;
        bool[] on;
        Theme theme;
        int renderWidth, renderHeight, hoverM = -1;
        bool shown;
        List<Slot> onIcons = new List<Slot>();        // right mode: card positions (panel-local), one per metric icon
        string layoutKey = "";
        public bool UsesIcons, NoRoom;                 // UsesIcons: cards sit over the metric tray icons; NoRoom: nowhere to sit
        public bool IconOnTaskbar(int m)
        {
            Rectangle r = locator.Layout.Slots[m];
            return !r.IsEmpty && r.Top >= lastBar.Top - 2 && r.Bottom <= lastBar.Bottom + 2;
        }
        Rectangle lastBar;
        int tier = 2;                     // left: 2 full, 1 compact, 0 moved to the right
        DateTime iconGraceUntil;
        IntPtr ownedHandle, ownerTaskbar;

        // Metrics switched on whose icon isn't on the taskbar (right side): they wait under ^.
        public List<int> MissingIcons()
        {
            var list = new List<int>();
            if (on == null) return list;
            for (int m = 0; m < M.Count; m++) if (on[m] && !IconOnTaskbar(m)) list.Add(m);
            return list;
        }

        public TaskbarPanel(ContextMenuStrip menu, Action leftClick, HoverCard card) : base(0x8 /* TOPMOST */)
        {
            this.menu = menu;
            this.leftClick = leftClick;
            this.card = card;
            hoverDelay.Interval = 350;
            hoverDelay.Tick += delegate { hoverDelay.Stop(); ShowCard(); };
        }

        public void Render(History h, bool[] on, Theme t)
        {
            hist = h;
            this.on = (bool[])on.Clone();
            theme = t;
            if (shown) Redraw();   // hidden (fullscreen game, auto-hide): skip the work
        }

        void Redraw()
        {
            if (hist == null) return;
            if (UsesIcons && onIcons.Count > 0)
            {
                using (var b = PanelPainter.DrawOnSlots(k, renderWidth, renderHeight, onIcons, hist, theme, hoverM, slots)) Push(b);
                return;
            }
            if (renderWidth <= 0) renderWidth = PanelPainter.FullWidth(k, on);
            using (var b = PanelPainter.Draw(k, renderWidth, Math.Max(1, renderHeight), hist, on, theme, hoverM, slots)) Push(b);
        }

        // Called 4 times a second and whenever another window comes to the front.
        public void Place(PanelPlace mode, bool menuOpen)
        {
            try
            {
                locator.Active = mode != PanelPlace.Off;
                if (mode == PanelPlace.Off || hist == null) { UsesIcons = false; NoRoom = false; Conceal(); return; }
                IntPtr tb = PN.FindWindow("Shell_TrayWnd", null);
                Rectangle bar = PN.Rect(tb);
                if (bar.IsEmpty || !PN.IsWindowVisible(tb) || bar.Height > bar.Width) { Conceal(); return; }
                lastBar = bar;
                // Owned windows always stay above their owner: make the taskbar our owner, so clicking it
                // can't cover the panel even for a moment (that was the blink). Redo it if Explorer restarts.
                if (Handle != ownedHandle || tb != ownerTaskbar)
                {
                    if (Handle != ownedHandle) { shown = false; layoutKey = ""; }
                    PN.SetOwner(Handle, tb);
                    ownedHandle = Handle;
                    ownerTaskbar = tb;
                }
                Rectangle mon = Screen.FromRectangle(bar).Bounds;
                Rectangle onScreen = Rectangle.Intersect(bar, mon);
                if (onScreen.Height < bar.Height * 0.6f || FullscreenAppOn(mon)) { Conceal(); return; }   // auto-hidden or a game

                TaskbarLayout L = locator.Layout;
                int full = PanelPainter.FullWidth(k, on), compact = PanelPainter.CompactWidth(k, on);
                int gap = R(8 * k), hyst = R(16 * k);
                int cardH = R(PanelPainter.CardHeight(k, bar.Height));
                int ny = bar.Top + (bar.Height - cardH) / 2, nx = 0, width = full, height = cardH;

                // Free space for a stand-alone panel: full size, else compact, else (left mode) go right.
                // Growing back needs a little spare room, so the panel doesn't flip back and forth.
                int left, limit; bool alignRight;
                FreeStretch(L, bar, gap, out left, out limit, out alignRight);
                int avail = limit - left;
                if (tier == 2) { if (avail < full) tier = avail >= compact ? 1 : 0; }
                else if (tier == 1) { if (avail >= full + hyst) tier = 2; else if (avail < compact) tier = 0; }
                else { if (avail >= full + hyst) tier = 2; else if (avail >= compact + hyst) tier = 1; }

                bool right = mode == PanelPlace.Right || tier == 0;
                if (!right) { width = tier == 2 ? full : compact; nx = alignRight ? limit - width : left; }

                var cards = new List<Slot>();
                if (right)
                {
                    // Each metric's own tray icon holds its place on the taskbar (Windows moves the others aside);
                    // draw a compact card exactly over it.
                    if (!UsesIcons) iconGraceUntil = DateTime.Now.AddSeconds(3);   // icons are about to appear
                    UsesIcons = true;
                    Rectangle union = Rectangle.Empty;
                    for (int m = 0; m < M.Count; m++)
                        if (on[m] && IconOnTaskbar(m))
                        {
                            Rectangle r = L.Slots[m];
                            cards.Add(new Slot { M = m, R = r });
                            union = union.IsEmpty ? r : Rectangle.Union(union, r);
                        }
                    if (cards.Count > 0)
                    {
                        nx = union.Left; ny = bar.Top;
                        width = union.Width; height = bar.Height;
                        for (int i = 0; i < cards.Count; i++)
                        {
                            Rectangle r = cards[i].R;
                            cards[i] = new Slot { M = cards[i].M, R = new Rectangle(r.Left - union.Left, 0, r.Width, bar.Height) };
                        }
                    }
                    else if (avail >= compact)
                    {
                        // icons aren't on the taskbar (they wait under ^): free space, full or compact, covering nothing
                        width = avail >= full ? full : compact;
                        nx = alignRight ? limit - width : left;
                    }
                    else if (DateTime.Now < iconGraceUntil) { Conceal(); return; }
                    else { NoRoom = true; Conceal(); return; }   // last resort: the small tray icons
                }
                else UsesIcons = false;
                NoRoom = false;

                locator.Fast = right;
                var key = new StringBuilder().Append(width).Append('x').Append(height);
                foreach (var c in cards) key.Append('|').Append(c.M).Append(':').Append(c.R.X).Append(',').Append(c.R.Width);
                if (key.ToString() != layoutKey)
                {
                    layoutKey = key.ToString();
                    onIcons = cards;
                    renderWidth = width;
                    renderHeight = height;
                    Redraw();
                }
                bool moved = nx != X || ny != Y;
                X = nx; Y = ny;
                if (!shown)
                {
                    Redraw();
                    PN.SetWindowPos(Handle, PN.HWND_TOPMOST, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOACTIVATE | PN.SWP_SHOWWINDOW);
                    shown = true;
                }
                else if (moved || (!menuOpen && TaskbarAbove(tb)))
                    PN.SetWindowPos(Handle, PN.HWND_TOPMOST, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOACTIVATE);  // a taskbar click lifts it over us
            }
            catch { }
        }

        // The free stretch of taskbar the panel may use without covering anything.
        // Windows 11 (centered icons): from the weather widget to the Start button.
        // Windows 10 or a left-aligned taskbar: between the last app button and the tray, hugging the tray.
        void FreeStretch(TaskbarLayout L, Rectangle bar, int gap, out int left, out int limit, out bool alignRight)
        {
            bool centered = !L.Start.IsEmpty && L.Start.Left > bar.Left + bar.Width / 6;
            if (centered)
            {
                left = bar.Left + gap;
                if (!L.Widgets.IsEmpty && L.Widgets.Left < bar.Left + bar.Width / 3) left = L.Widgets.Right + gap;
                limit = L.Start.Left - gap;
                alignRight = false;
                return;
            }
            left = (L.AppsRight > 0 ? L.AppsRight : bar.Left + bar.Width / 2) + gap;
            int trayLeft = !L.TrayLeft.IsEmpty ? L.TrayLeft.Left : bar.Right - R(300 * k);
            if (!L.Widgets.IsEmpty && L.Widgets.Left > left && L.Widgets.Left < trayLeft) trayLeft = L.Widgets.Left;   // weather next to the tray
            limit = trayLeft - gap;
            alignRight = true;
        }

        void Conceal()
        {
            if (!shown) return;
            card.HideFor(this);
            PN.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, PN.SWP_HIDEWINDOW | PN.SWP_NOMOVE | PN.SWP_NOSIZE | PN.SWP_NOZORDER | PN.SWP_NOACTIVATE);
            shown = false;
        }

        bool TaskbarAbove(IntPtr tb)
        {
            for (IntPtr p = PN.GetWindow(Handle, PN.GW_HWNDPREV); p != IntPtr.Zero; p = PN.GetWindow(p, PN.GW_HWNDPREV))
                if (p == tb) return true;
            return false;
        }

        bool FullscreenAppOn(Rectangle mon)
        {
            IntPtr fg = PN.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle) return false;
            string c = PN.Class(fg);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd" || c == "Windows.UI.Core.CoreWindow")
                return false;
            Rectangle r = PN.Rect(fg);
            return r.Left <= mon.Left && r.Top <= mon.Top && r.Right >= mon.Right && r.Bottom >= mon.Bottom;
        }

        public void Poke() { locator.Poke(); }

        int HitCard(Point p)
        {
            foreach (var s in slots) if (s.R.Contains(p)) return s.M;
            return -1;
        }

        void ShowCard()
        {
            foreach (var s in slots)
                if (s.M == hoverM) { card.ShowFor(this, hoverM, ScreenRect(s.R), true, Hint); return; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int m = HitCard(e.Location);
            if (m != hoverM)
            {
                hoverM = m;
                Redraw();
                card.HideFor(this);
                hoverDelay.Stop();
                if (m >= 0) hoverDelay.Start();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hoverM = -1;
            hoverDelay.Stop();
            card.HideFor(this);
            Redraw();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            card.HideFor(this);
            if (e.Button == MouseButtons.Right)
            {
                PN.SetForegroundWindow(Handle);
                menu.Show(Cursor.Position);
            }
            else if (e.Button == MouseButtons.Left) leftClick();
            base.OnMouseUp(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { locator.Dispose(); hoverDelay.Dispose(); }
            base.Dispose(disposing);
        }
    }
}