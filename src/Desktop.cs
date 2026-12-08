// TrayMeter: the desktop widget. Lives right above the desktop (under every window),
// can be dragged anywhere, and steps aside so it never covers desktop icons.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TrayMeter
{
    // Where the desktop icons are (UI Automation on the desktop list, every 2 s, background thread).
    sealed class DesktopIcons : IDisposable
    {
        volatile Rectangle[] rects = new Rectangle[0];
        int version, busy;
        readonly System.Threading.Timer timer;

        public DesktopIcons() { timer = new System.Threading.Timer(delegate { Scan(); }, null, 0, 2000); }

        public Rectangle[] Rects { get { return rects; } }
        public int Version { get { return Thread.VolatileRead(ref version); } }

        public static IntPtr DesktopHost()
        {
            IntPtr pm = PN.FindWindow("Progman", null);
            if (pm != IntPtr.Zero && PN.FindWindowEx(pm, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return pm;
            IntPtr w = IntPtr.Zero;
            while ((w = PN.FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero)
                if (PN.FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return w;
            return pm;
        }

        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern int MapWindowPoints(IntPtr from, IntPtr to, ref PN.RECT r, int n);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr p, IntPtr addr, IntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(IntPtr p, IntPtr addr, IntPtr size, uint type);
        [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr p, IntPtr addr, ref PN.RECT data, IntPtr size, out IntPtr written);
        [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr p, IntPtr addr, out PN.RECT data, IntPtr size, out IntPtr read);

        // The desktop is a list view inside Explorer; ask it for each icon's rectangle (LVM_GETITEMRECT).
        public static List<Rectangle> ReadIcons(IntPtr list)
        {
            var found = new List<Rectangle>();
            int pid;
            GetWindowThreadProcessId(list, out pid);
            IntPtr proc = OpenProcess(0x0008 | 0x0010 | 0x0020 | 0x0400, false, pid);   // VM_OPERATION | VM_READ | VM_WRITE | QUERY_INFORMATION
            if (proc == IntPtr.Zero) return found;
            IntPtr mem = VirtualAllocEx(proc, IntPtr.Zero, (IntPtr)4096, 0x3000, 0x04);
            try
            {
                if (mem == IntPtr.Zero) return found;
                int count = (int)SendMessage(list, 0x1004 /* LVM_GETITEMCOUNT */, IntPtr.Zero, IntPtr.Zero);
                for (int i = 0; i < count && i < 2000; i++)
                {
                    var r = new PN.RECT { L = 0 /* LVIR_BOUNDS */ };
                    IntPtr io;
                    if (!WriteProcessMemory(proc, mem, ref r, (IntPtr)16, out io)) break;
                    if (SendMessage(list, 0x100E /* LVM_GETITEMRECT */, (IntPtr)i, mem) == IntPtr.Zero) continue;
                    if (!ReadProcessMemory(proc, mem, out r, (IntPtr)16, out io)) break;
                    MapWindowPoints(list, IntPtr.Zero, ref r, 2);
                    if (r.R > r.L && r.B > r.T) found.Add(Rectangle.FromLTRB(r.L, r.T, r.R, r.B));
                }
            }
            finally
            {
                if (mem != IntPtr.Zero) VirtualFreeEx(proc, mem, IntPtr.Zero, 0x8000);
                CloseHandle(proc);
            }
            return found;
        }

        void Scan()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var found = new List<Rectangle>();
                IntPtr def = PN.FindWindowEx(DesktopHost(), IntPtr.Zero, "SHELLDLL_DefView", null);
                IntPtr list = PN.FindWindowEx(def, IntPtr.Zero, "SysListView32", null);
                if (list != IntPtr.Zero && PN.IsWindowVisible(list)) found = ReadIcons(list);
                var arr = found.ToArray();
                if (!Same(arr, rects)) { rects = arr; Interlocked.Increment(ref version); }
            }
            catch { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        static bool Same(Rectangle[] a, Rectangle[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void Dispose() { timer.Dispose(); }
    }

    static class DesktopPainter
    {
        public static Bitmap Draw(float k, History h, bool[] on, Theme t, bool hover, int hoverM, List<Slot> slots)
        {
            slots.Clear();
            int n = 0;
            for (int m = 0; m < M.Count; m++) if (on[m]) n++;
            float pad = 12 * k, rowH = 46 * k;
            int w = (int)Math.Round(300 * k), hgt = (int)Math.Round(2 * pad + n * rowH);
            Graphics g; var bmp = Painter.Canvas(w, hgt, out g);
            using (g)
            {
                using (var card = Painter.Rounded(new RectangleF(0.5f, 0.5f, w - 1f, hgt - 1f), 14 * k))
                {
                    using (var b = new SolidBrush(t.Light ? Color.FromArgb(220, 248, 248, 250) : Color.FromArgb(190, 22, 24, 28))) g.FillPath(b, card);
                    using (var p = new Pen(t.Light ? Color.FromArgb(hover ? 70 : 35, 0, 0, 0) : Color.FromArgb(hover ? 80 : 38, 255, 255, 255), 1f)) g.DrawPath(p, card);
                }
                int row = 0;
                for (int m = 0; m < M.Count; m++)
                {
                    if (!on[m]) continue;
                    float y0 = pad + row * rowH;
                    Row(g, k, m, w, y0, rowH, h, t, m == hoverM);
                    slots.Add(new Slot { M = m, R = new Rectangle(0, (int)y0, w, (int)rowH) });
                    row++;
                }
            }
            return bmp;
        }

        static void Row(Graphics g, float k, int m, int w, float y0, float rowH, History h, Theme t, bool hover)
        {
            Color c = t.Tint(m, h.Hot(m));
            float gx = 104 * k, gy = y0 + 5 * k, gw = w - gx - 14 * k, gh = rowH - 10 * k;
            using (var tile = Painter.Rounded(new RectangleF(gx, gy, gw, gh), 6 * k))
            {
                using (var b = new SolidBrush(Color.FromArgb(hover ? 55 : 30, t.Metric[m]))) g.FillPath(b, tile);
                g.SetClip(tile);
                const int n = 60;
                float top = gy + 3 * k, span = gh - 3 * k;
                PointF[] l0 = Painter.Line(h.H[m][0], h.Newest, n, h.Scale[m], gx, gw, top, span);
                Painter.Area(g, l0, gy + gh, Color.FromArgb(105, c));
                Painter.Stroke(g, l0, c, Math.Max(1f, 1.5f * k));
                if (M.IsRate(m))
                    Painter.Stroke(g, Painter.Line(h.H[m][1], h.Newest, n, h.Scale[m], gx, gw, top, span), Color.FromArgb(200, t.Second), Math.Max(1f, 1.3f * k));
                g.ResetClip();
            }

            float x = 16 * k;
            float lw = Painter.Text(g, M.Short[m], x, y0 + 5 * k, 8.5f * k, 60 * k, t.Metric[m]);
            Color dim = Color.FromArgb(150, t.Ink);
            if (!M.IsRate(m))
            {
                if (m == M.Ram)
                    Painter.Text(g, string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.0} / {1:0} GB", h.RamUsedGb, h.RamTotalGb), x + lw + 5 * k, y0 + 5 * k, 8.5f * k, gx - x - lw - 12 * k, dim);
                float nw = Painter.Text(g, h.Main(m), x, y0 + 19 * k, 20 * k, 62 * k, h.Hot(m) ? t.Hot : t.Ink);
                Painter.Text(g, "%", x + nw + 2 * k, y0 + 28 * k, 11 * k, 14 * k, dim);
            }
            else
            {
                Painter.Text(g, M.Unit[m], x + lw + 5 * k, y0 + 6 * k, 7.5f * k, gx - x - lw - 12 * k, dim);
                for (int s = 0; s < 2; s++)
                {
                    float top = y0 + (s == 0 ? 18.5f : 32f) * k, cap = 10.5f * k;
                    Color sc = s == 0 ? t.Metric[m] : t.Second;
                    float mw = Painter.Marker(g, m, s, x, top, cap, sc);
                    Painter.Text(g, Fmt.Rate(h.Now[m][s]), x + mw + 4 * k, top, cap, gx - x - mw - 14 * k, sc);
                }
            }
        }
    }

    sealed class DesktopWidget : LayeredWindow
    {
        public const string Hint = "Click: Task Manager · Right-click: settings\nDrag to move";
        readonly ContextMenuStrip menu;
        readonly Action leftClick;
        readonly Action<Point> save;
        readonly HoverCard card;
        readonly DesktopIcons icons = new DesktopIcons();
        readonly System.Windows.Forms.Timer hoverDelay = new System.Windows.Forms.Timer();
        readonly List<Slot> slots = new List<Slot>();
        History hist;
        bool[] on;
        Theme theme;
        bool hover, placed, down, dragging;
        int hoverM = -1, seenIcons = -1;
        Point downAt, startPos;
        readonly Point? wanted;

        public DesktopWidget(ContextMenuStrip menu, Action leftClick, Point? pos, Action<Point> save, HoverCard card) : base(0)
        {
            this.menu = menu;
            this.leftClick = leftClick;
            this.save = save;
            this.card = card;
            wanted = pos;
            hoverDelay.Interval = 350;
            hoverDelay.Tick += delegate { hoverDelay.Stop(); ShowCard(); };
        }

        public void Render(History h, bool[] on, Theme t)
        {
            hist = h;
            this.on = (bool[])on.Clone();
            theme = t;
            if (placed && Covered()) { stale = true; return; }   // a window covers it: nothing to see, nothing to draw
            stale = false;
            int oldH = H;
            Redraw();
            if (!placed)
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Point p = wanted.HasValue ? wanted.Value : new Point(wa.Right - W - R(24 * k), wa.Top + R(24 * k));
                Rectangle all = SystemInformation.VirtualScreen;
                if (!all.IntersectsWith(new Rectangle(p, new Size(W, H)))) p = new Point(wa.Right - W - R(24 * k), wa.Top + R(24 * k));
                X = p.X; Y = p.Y;
                placed = true;
                Keep();                     // take the spot right above the desktop while still hidden
                PN.SetWindowPos(Handle, IntPtr.Zero, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOACTIVATE | PN.SWP_SHOWWINDOW | PN.SWP_NOZORDER);
                StepAsideFromIcons();
            }
            else if (H != oldH) StepAsideFromIcons();   // a graph was switched on/off
        }

        void Redraw()
        {
            if (hist == null) return;
            using (var b = DesktopPainter.Draw(k, hist, on, theme, hover, hoverM, slots)) Push(b);
        }

        // Called 4 times a second and on every focus change.
        public void Keep()
        {
            if (!placed) return;
            try
            {
                // stay directly above the desktop: under every window, above the wallpaper
                IntPtr host = DesktopIcons.DesktopHost();
                if (host != IntPtr.Zero && !RightAbove(host))
                {
                    IntPtr prev = PN.GetWindow(host, PN.GW_HWNDPREV);
                    if (prev != Handle)
                        PN.SetWindowPos(Handle, prev == IntPtr.Zero ? IntPtr.Zero : prev, 0, 0, 0, 0, PN.SWP_NOMOVE | PN.SWP_NOSIZE | PN.SWP_NOACTIVATE);
                }
                if (!dragging && icons.Version != seenIcons) StepAsideFromIcons();
                if (stale && !Covered()) { stale = false; Redraw(); }
            }
            catch { }
        }

        bool stale;

        // The window in front covers the whole widget (e.g. a maximized app).
        bool Covered()
        {
            IntPtr fg = PN.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle) return false;
            string c = PN.Class(fg);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;
            return PN.Rect(fg).Contains(new Rectangle(X, Y, W, H));
        }

        bool RightAbove(IntPtr host)
        {
            for (IntPtr p = PN.GetWindow(Handle, PN.GW_HWNDNEXT); p != IntPtr.Zero; p = PN.GetWindow(p, PN.GW_HWNDNEXT))
            {
                if (p == host) return true;
                if (PN.IsWindowVisible(p)) return false;   // a visible window sits between us and the desktop
            }
            return false;                                  // we are below the desktop
        }

        void StepAsideFromIcons()
        {
            seenIcons = icons.Version;
            var me = new Rectangle(X, Y, W, H);
            Point p = FreeSpot(me, Screen.FromRectangle(me).WorkingArea, icons.Rects, R(6 * k), R(10 * k));
            if (p != me.Location)
            {
                X = p.X; Y = p.Y;
                PN.SetWindowPos(Handle, IntPtr.Zero, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOZORDER | PN.SWP_NOACTIVATE);
                save(p);
            }
        }

        static bool Hits(Rectangle r, Rectangle[] icons, int margin)
        {
            foreach (var i in icons) if (r.IntersectsWith(Rectangle.Inflate(i, margin, margin))) return true;
            return false;
        }

        // Nearest spot inside the work area that touches no icon.
        static Point FreeSpot(Rectangle want, Rectangle area, Rectangle[] icons, int margin, int step)
        {
            if (area.Width < want.Width || area.Height < want.Height) return want.Location;
            int x = Math.Max(area.Left, Math.Min(want.X, area.Right - want.Width));
            int y = Math.Max(area.Top, Math.Min(want.Y, area.Bottom - want.Height));
            var r = new Rectangle(x, y, want.Width, want.Height);
            if (!Hits(r, icons, margin)) return r.Location;
            long best = long.MaxValue;
            Point bp = r.Location;
            int maxX = area.Right - want.Width, maxY = area.Bottom - want.Height;
            for (int yy = area.Top; ; yy = Math.Min(yy + step, maxY))
            {
                for (int xx = area.Left; ; xx = Math.Min(xx + step, maxX))
                {
                    var c = new Rectangle(xx, yy, want.Width, want.Height);
                    if (!Hits(c, icons, margin))
                    {
                        long dx = xx - want.X, dy = yy - want.Y, d = dx * dx + dy * dy;
                        if (d < best) { best = d; bp = c.Location; }
                    }
                    if (xx >= maxX) break;
                }
                if (yy >= maxY) break;
            }
            return bp;
        }

        int HitRow(Point p)
        {
            foreach (var s in slots) if (s.R.Contains(p)) return s.M;
            return -1;
        }

        void ShowCard()
        {
            foreach (var s in slots)
                if (s.M == hoverM) { card.ShowFor(this, hoverM, ScreenRect(s.R), true, Hint); return; }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                down = true;
                dragging = false;
                downAt = Cursor.Position;
                startPos = new Point(X, Y);
                Capture = true;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (down)
            {
                Point c = Cursor.Position;
                int dx = c.X - downAt.X, dy = c.Y - downAt.Y;
                if (!dragging && (Math.Abs(dx) > SystemInformation.DragSize.Width || Math.Abs(dy) > SystemInformation.DragSize.Height))
                {
                    dragging = true;
                    hoverDelay.Stop();
                    card.HideFor(this);
                }
                if (dragging)
                {
                    X = startPos.X + dx; Y = startPos.Y + dy;
                    PN.SetWindowPos(Handle, IntPtr.Zero, X, Y, 0, 0, PN.SWP_NOSIZE | PN.SWP_NOZORDER | PN.SWP_NOACTIVATE);
                }
            }
            else
            {
                if (!hover) { hover = true; Redraw(); }
                int m = HitRow(e.Location);
                if (m != hoverM)
                {
                    hoverM = m;
                    Redraw();
                    card.HideFor(this);
                    hoverDelay.Stop();
                    if (m >= 0) hoverDelay.Start();
                }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Capture = false;
                bool wasDrag = dragging;
                down = dragging = false;
                if (wasDrag) { save(new Point(X, Y)); StepAsideFromIcons(); }
                else { card.HideFor(this); leftClick(); }
            }
            else if (e.Button == MouseButtons.Right)
            {
                card.HideFor(this);
                PN.SetForegroundWindow(Handle);
                menu.Show(Cursor.Position);
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = false;
            hoverM = -1;
            hoverDelay.Stop();
            card.HideFor(this);
            Redraw();
            base.OnMouseLeave(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { card.HideFor(this); icons.Dispose(); hoverDelay.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
