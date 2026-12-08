// TrayMeter: the app — settings, menu, tray icons, and wiring of taskbar panel / desktop widget / hover card.
// Command line:
//   TrayMeter.exe                      run
//   TrayMeter.exe --preview out.png    render a picture of every view
//   TrayMeter.exe --ico out.ico        render the app icon
//   TrayMeter.exe --sample N out.txt   log N one-second readings with top-3 lists (self-check)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TrayMeter
{
    sealed class TrayApp : ApplicationContext
    {
        const string SettingsKey = @"Software\TrayMeter";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string TrayHint = "Click: Task Manager · Right-click: menu";

        readonly NotifyIcon[] icons = new NotifyIcon[M.Count];      // one per metric (uid 1..5)
        readonly NotifyIcon control;                                 // always in the tray: the place to right-click (uid 6)
        readonly IntPtr[] hicon = new IntPtr[M.Count];
        readonly Icon[] iconObj = new Icon[M.Count];
        readonly IntPtr logoHandle;
        readonly Metrics metrics = new Metrics();
        readonly History hist = new History();
        readonly ProcStats procs = new ProcStats();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer placeTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer promoteTimer = new System.Windows.Forms.Timer();
        int promoteRuns;
        bool trayFallback;
        string iconState = "";
        EventWaitHandle exitSignal;

        // Defaults = the look chosen on 2026-12-08: tray graphs with the name band on top, panel on the taskbar after the weather.
        Look look = Look.Graph;
        GraphLabel label = GraphLabel.Band;
        PanelPlace place = PanelPlace.Left;
        bool desktopOn;
        Point? deskPos;
        readonly bool[] on = { true, true, true, false, false };
        int intervalMs = 1000;

        readonly int size;
        readonly ContextMenuStrip menu;
        readonly HoverCard card;
        readonly TaskbarPanel panel;
        DesktopWidget desk;
        Theme theme;
        readonly Dictionary<Look, ToolStripMenuItem> lookItems = new Dictionary<Look, ToolStripMenuItem>();
        readonly Dictionary<GraphLabel, ToolStripMenuItem> labelItems = new Dictionary<GraphLabel, ToolStripMenuItem>();
        readonly Dictionary<PanelPlace, ToolStripMenuItem> placeItems = new Dictionary<PanelPlace, ToolStripMenuItem>();
        readonly Dictionary<int, ToolStripMenuItem> speedItems = new Dictionary<int, ToolStripMenuItem>();
        readonly ToolStripMenuItem[] metricItems = new ToolStripMenuItem[M.Count];
        ToolStripMenuItem autostartItem, deskItem, labelHeader;
        PN.WinEventProc foregroundHook;
        IntPtr hook;

        public TrayApp()
        {
            LoadSettings();
            KeepAutostartPathFresh();
            size = Math.Max(16, Native.GetSystemMetrics(49 /* SM_CXSMICON */));
            menu = BuildMenu();
            for (int m = 0; m < M.Count; m++)
            {
                var ni = new NotifyIcon();
                ni.ContextMenuStrip = menu;
                ni.Text = "TrayMeter";
                ni.MouseClick += OnIconClick;
                ni.MouseMove += delegate { trayHoverAt = DateTime.Now; };
                icons[m] = ni;
            }
            using (var b = Extras.Logo(size)) logoHandle = b.GetHicon();
            control = new NotifyIcon();
            control.Icon = Icon.FromHandle(logoHandle);
            control.Text = "TrayMeter\nRight-click: settings · Click: Task Manager";
            control.ContextMenuStrip = menu;
            control.MouseClick += OnIconClick;
            card = new HoverCard(procs);
            panel = new TaskbarPanel(menu, OpenTaskManager, card);

            Tick();
            ApplyTray();
            ApplyDesktop();

            // keep the panel on the taskbar, hide it for fullscreen games, react at once when focus changes
            PlaceAll();
            placeTimer.Interval = 500;   // the panel is owned by the taskbar, so this is only for moves and fullscreen
            placeTimer.Tick += delegate { PlaceAll(); };
            placeTimer.Start();
            foregroundHook = delegate { PlaceAll(); };
            hook = PN.SetWinEventHook(3, 3, IntPtr.Zero, foregroundHook, 0, 0, 0x2);   // EVENT_SYSTEM_FOREGROUND, skip own process

            // "TrayMeter.exe --exit" closes the running copy cleanly (tray icons removed properly)
            exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TrayMeter.Exit");
            ThreadPool.RegisterWaitForSingleObject(exitSignal, delegate { try { panel.BeginInvoke(new Action(ExitThread)); } catch { } }, null, -1, true);

            timer.Interval = intervalMs;
            timer.Tick += delegate { Tick(); };
            timer.Start();

            // Windows 11 hides new tray icons in the overflow. Ask for ours to be shown once; later the user's choice wins.
            promoteTimer.Interval = 1500;
            promoteTimer.Tick += delegate
            {
                PromoteOwnIcons();
                if (++promoteRuns >= 6) promoteTimer.Stop();
            };
            promoteTimer.Start();
        }

        // ---------- data and drawing

        void Tick()
        {
            try
            {
                metrics.Sample();
                hist.Push(metrics);
                procs.Sample(metrics.GpuByPid, Live);
                theme = new Theme(Theme.TaskbarIsLight());
                Render();
                card.RefreshCard();
            }
            catch { /* keep running; next tick tries again */ }
        }

        // Someone may be reading a top-3 right now: a card is open or a tray tooltip was hovered lately.
        DateTime trayHoverAt;
        bool Live { get { return card.IsShown || (DateTime.Now - trayHoverAt).TotalSeconds < 15; } }

        bool TrayMode { get { return place == PanelPlace.Off || trayFallback; } }
        bool IconMode { get { return !TrayMode && panel.UsesIcons; } }   // right side: cards drawn over the metric icons

        void Render()
        {
            if (theme == null) theme = new Theme(Theme.TaskbarIsLight());
            if (TrayMode) RenderTray();
            else if (IconMode) RenderUnderCards();
            if (place != PanelPlace.Off) panel.Render(hist, on, theme);
            if (desk != null) desk.Render(hist, on, theme);
        }

        void RenderTray()
        {
            if (look == Look.Bars)
            {
                SetIcon(0, Painter.Bars(size, hist, on, theme));
                if (Live || iconTip[0] == null) SetTipOnce(0, procs.TrayTextAll(on, TrayHint));
                return;
            }
            for (int m = 0; m < M.Count; m++)
            {
                if (!on[m]) continue;
                Bitmap b = look == Look.Numbers ? Painter.Number(size, m, hist, theme)
                         : look == Look.Tank ? Painter.Tank(size, m, hist, theme)
                         : Painter.Graph(size, m, hist, theme, label);
                SetIcon(m, b);
                if (Live || iconTip[m] == null) SetTipOnce(m, procs.TrayText(m, TrayHint));   // tooltips only while someone hovers
            }
        }

        // Right side: an icon on the taskbar is just a placeholder under its card (drawn invisible);
        // an icon still waiting under ^ shows its graph, so it's easy to find and drag out.
        void RenderUnderCards()
        {
            for (int m = 0; m < M.Count; m++)
            {
                if (!on[m]) continue;
                if (panel.IconOnTaskbar(m))
                {
                    // hidden under its card: draw it once, then leave Explorer alone
                    if (!iconBlank[m])
                    {
                        var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(b)) g.Clear(Color.FromArgb(1, 0, 0, 0));
                        SetIcon(m, b);
                        iconBlank[m] = true;
                    }
                    SetTipOnce(m, ProcStats.HeaderFor(m));
                }
                else
                {
                    SetIcon(m, Painter.Graph(size, m, hist, theme, label));
                    if (Live || iconTip[m] == null || !iconTip[m].EndsWith("Drag me onto the taskbar")) SetTipOnce(m, procs.TrayText(m, "Drag me onto the taskbar"));
                }
            }
        }

        readonly bool[] iconBlank = new bool[M.Count];
        readonly string[] iconTip = new string[M.Count];

        void SetTipOnce(int m, string text)
        {
            if (iconTip[m] == text) return;
            iconTip[m] = text;
            SetTip(icons[m], text);
        }

        void SetIcon(int i, Bitmap bmp)
        {
            iconBlank[i] = false;
            IntPtr h = bmp.GetHicon();
            bmp.Dispose();
            Icon ic = Icon.FromHandle(h);
            icons[i].Icon = ic;
            if (iconObj[i] != null) iconObj[i].Dispose();
            if (hicon[i] != IntPtr.Zero) Native.DestroyIcon(hicon[i]);
            iconObj[i] = ic;
            hicon[i] = h;
        }

        // WinForms caps tray tooltips at 63 characters; Windows allows 127.
        static readonly FieldInfo niText = typeof(NotifyIcon).GetField("text", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo niAdded = typeof(NotifyIcon).GetField("added", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo niUpdate = typeof(NotifyIcon).GetMethod("UpdateIcon", BindingFlags.NonPublic | BindingFlags.Instance);

        static void SetTip(NotifyIcon ni, string text)
        {
            if (text.Length > 127) text = text.Substring(0, 127);
            try
            {
                if (niText != null && niAdded != null && niUpdate != null)
                {
                    niText.SetValue(ni, text);
                    if ((bool)niAdded.GetValue(ni)) niUpdate.Invoke(ni, new object[] { true });
                    return;
                }
            }
            catch { }
            ni.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        // Tray mode: the graph icons. Taskbar mode: one TrayMeter icon to right-click
        // (plus, on the right side, the metric icons hidden under their cards).
        void ApplyTray()
        {
            bool tray = TrayMode, under = IconMode;
            for (int m = 0; m < M.Count; m++)
            {
                bool vis = tray ? (look == Look.Bars ? m == 0 : on[m]) : under && on[m];
                if (icons[m].Visible != vis) { icons[m].Visible = vis; panel.Poke(); }   // the tray changed: look again
            }
            bool c = place != PanelPlace.Off;
            if (control.Visible != c) control.Visible = c;
        }

        void ApplyDesktop()
        {
            if (desktopOn && desk == null)
            {
                desk = new DesktopWidget(menu, OpenTaskManager, deskPos, SaveDeskPos, card);
                desk.Render(hist, on, theme ?? new Theme(Theme.TaskbarIsLight()));
            }
            else if (!desktopOn && desk != null)
            {
                desk.Dispose();
                desk = null;
            }
        }

        void SaveDeskPos(Point p) { deskPos = p; SaveSettings(); }

        void PlaceAll()
        {
            panel.Place(place, menu.Visible);
            // When the layout of icons changes (fallback, an icon dragged onto the taskbar...), redraw and re-show.
            var sb = new StringBuilder().Append(place).Append(panel.NoRoom).Append(panel.UsesIcons);
            for (int m = 0; m < M.Count; m++) sb.Append(on[m] && panel.IconOnTaskbar(m) ? '1' : '0');
            string state = sb.ToString();
            if (state != iconState)
            {
                iconState = state;
                trayFallback = place != PanelPlace.Off && panel.NoRoom;
                Render();
                ApplyTray();
            }
            TellAboutMissingIcons();
            if (desk != null) desk.Keep();
        }

        // Right side: Windows lets only the user put a new icon on the taskbar. Say once which ones to drag out of ^.
        string missingKey = "", toldKey;
        DateTime missingSince;

        void TellAboutMissingIcons()
        {
            if (!IconMode) { missingKey = ""; return; }
            var names = panel.MissingIcons().ConvertAll(x => M.Short[x]);
            string key = string.Join(", ", names.ToArray());
            if (key != missingKey) { missingKey = key; missingSince = DateTime.Now; return; }
            if (key.Length == 0 || key == toldKey || (DateTime.Now - missingSince).TotalSeconds < 5) return;
            toldKey = key;
            try { using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey)) k.SetValue("ToldMissing", key); } catch { }
            control.ShowBalloonTip(10000, "Drag " + key + " onto the taskbar",
                "To show " + key + " by the tray as cards, drag their icons out of ^ onto the taskbar. " +
                "Windows only lets you do this by hand, once.", ToolTipIcon.Info);
        }

        void OnIconClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) OpenTaskManager();
        }

        static void OpenTaskManager()
        {
            try { Process.Start("taskmgr.exe"); } catch { }
        }

        // ---------- menu

        static ToolStripMenuItem Header(ToolStripItemCollection items, string text)
        {
            var it = new ToolStripMenuItem(text);
            it.Enabled = false;
            items.Add(it);
            return it;
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.ShowImageMargin = true;
            Header(m.Items, "TrayMeter — show on:");
            AddPlace(m.Items, "Taskbar — left, after the weather", PanelPlace.Left);
            AddPlace(m.Items, "Taskbar — right, by the tray", PanelPlace.Right);
            AddPlace(m.Items, "Tray — small icons", PanelPlace.Off);
            deskItem = new ToolStripMenuItem("Also on the desktop");
            deskItem.Click += delegate { desktopOn = !desktopOn; SaveSettings(); ApplyDesktop(); };
            m.Items.Add(deskItem);
            m.Items.Add(new ToolStripSeparator());

            var graphs = new ToolStripMenuItem("Graphs");
            for (int i = 0; i < M.Count; i++)
            {
                int mm = i;
                var it = new ToolStripMenuItem(M.MenuName[i]);
                it.Click += delegate { ToggleMetric(mm); };
                metricItems[i] = it;
                graphs.DropDownItems.Add(it);
            }
            // keep the list open while ticking several graphs
            graphs.DropDown.Closing += delegate(object s, ToolStripDropDownClosingEventArgs e)
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
            };
            m.Items.Add(graphs);

            var trayLook = new ToolStripMenuItem("Tray icon style");
            AddLook(trayLook, "Bars (one icon)", Look.Bars);
            AddLook(trayLook, "Numbers", Look.Numbers);
            AddLook(trayLook, "Tile with number", Look.Tank);
            AddLook(trayLook, "Graph", Look.Graph);
            trayLook.DropDownItems.Add(new ToolStripSeparator());
            labelHeader = Header(trayLook.DropDownItems, "Graph label:");
            AddLabel(trayLook, "None", GraphLabel.None);
            AddLabel(trayLook, "Letter in the corner: C · G · R", GraphLabel.Letter);
            AddLabel(trayLook, "Name on top: CPU / GPU / RAM", GraphLabel.Band);
            AddLabel(trayLook, "Name over the graph", GraphLabel.Overlay);
            AddLabel(trayLook, "Hardware icon", GraphLabel.Glyph);
            AddLabel(trayLook, "Watermark", GraphLabel.Watermark);
            AddLabel(trayLook, "Letter + number", GraphLabel.LetterNumber);
            m.Items.Add(trayLook);

            var speed = new ToolStripMenuItem("Update every");
            AddSpeed(speed, "0.5 s", 500);
            AddSpeed(speed, "1 s", 1000);
            AddSpeed(speed, "2 s", 2000);
            m.Items.Add(speed);

            autostartItem = new ToolStripMenuItem("Start with Windows");
            autostartItem.Click += delegate { SetAutostart(!AutostartOn()); };
            m.Items.Add(autostartItem);

            var tm = new ToolStripMenuItem("Task Manager");
            tm.Click += delegate { OpenTaskManager(); };
            m.Items.Add(tm);
            m.Items.Add(new ToolStripSeparator());

            var exit = new ToolStripMenuItem("Exit");
            exit.Click += delegate { ExitThread(); };
            m.Items.Add(exit);

            m.Opening += delegate
            {
                var r = new MenuRenderer(Theme.AppsAreLight());
                m.Renderer = r;
                SetRenderer(m.Items, r);
                foreach (var kv in placeItems) kv.Value.Checked = kv.Key == place;
                deskItem.Checked = desktopOn;
                for (int i = 0; i < M.Count; i++) metricItems[i].Checked = on[i];
                foreach (var kv in lookItems) kv.Value.Checked = kv.Key == look;
                foreach (var kv in labelItems) { kv.Value.Checked = kv.Key == label; kv.Value.Enabled = look == Look.Graph; }
                foreach (var kv in speedItems) kv.Value.Checked = kv.Key == intervalMs;
                autostartItem.Checked = AutostartOn();
            };
            return m;
        }

        static void SetRenderer(ToolStripItemCollection items, ToolStripRenderer r)
        {
            foreach (ToolStripItem it in items)
            {
                var mi = it as ToolStripMenuItem;
                if (mi == null || !mi.HasDropDownItems) continue;
                mi.DropDown.Renderer = r;
                SetRenderer(mi.DropDownItems, r);
            }
        }

        void AddPlace(ToolStripItemCollection items, string text, PanelPlace p)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += delegate
            {
                place = p;
                SaveSettings();
                Render();
                ApplyTray();
                PlaceAll();
            };
            placeItems[p] = it;
            items.Add(it);
        }

        void ToggleMetric(int m)
        {
            int count = 0;
            foreach (bool b in on) if (b) count++;
            if (on[m] && count == 1) return;   // keep at least one graph
            on[m] = !on[m];
            metricItems[m].Checked = on[m];
            SaveSettings();
            Render();
            ApplyTray();
            PlaceAll();
        }

        void AddLook(ToolStripMenuItem parent, string text, Look l)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += delegate
            {
                look = l;
                SaveSettings();
                Render();
                ApplyTray();
                promoteRuns = 0;
                promoteTimer.Start();
            };
            lookItems[l] = it;
            parent.DropDownItems.Add(it);
        }

        void AddLabel(ToolStripMenuItem parent, string text, GraphLabel l)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += delegate { label = l; SaveSettings(); Render(); };
            labelItems[l] = it;
            parent.DropDownItems.Add(it);
        }

        void AddSpeed(ToolStripMenuItem parent, string text, int ms)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += delegate { intervalMs = ms; timer.Interval = ms; SaveSettings(); };
            speedItems[ms] = it;
            parent.DropDownItems.Add(it);
        }

        // ---------- settings (HKCU\Software\TrayMeter)

        static T ParseEnum<T>(object v, T fallback)
        {
            try { return v is string ? (T)Enum.Parse(typeof(T), (string)v) : fallback; } catch { return fallback; }
        }

        void LoadSettings()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (k == null) return;
                    look = ParseEnum(k.GetValue("Style"), look);
                    label = ParseEnum(k.GetValue("GraphLabel"), label);
                    place = ParseEnum(k.GetValue("Panel"), place);
                    object ms = k.GetValue("IntervalMs");
                    if (ms is int && (int)ms >= 250 && (int)ms <= 10000) intervalMs = (int)ms;
                    string metricsOn = k.GetValue("Metrics") as string;
                    if (metricsOn != null)
                    {
                        var set = new List<string>(metricsOn.Split(','));
                        bool any = false;
                        for (int m = 0; m < M.Count; m++) { on[m] = set.Contains(M.Id[m]); any |= on[m]; }
                        if (!any) on[M.Cpu] = true;
                    }
                    toldKey = k.GetValue("ToldMissing") as string;
                    object d = k.GetValue("Desktop");
                    desktopOn = d is int && (int)d == 1;
                    string pos = k.GetValue("DeskPos") as string;
                    int x, y;
                    if (pos != null && pos.Split(',').Length == 2 && int.TryParse(pos.Split(',')[0], out x) && int.TryParse(pos.Split(',')[1], out y))
                        deskPos = new Point(x, y);
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    k.SetValue("Style", look.ToString());
                    k.SetValue("GraphLabel", label.ToString());
                    k.SetValue("Panel", place.ToString());
                    k.SetValue("IntervalMs", intervalMs, RegistryValueKind.DWord);
                    var ids = new List<string>();
                    for (int m = 0; m < M.Count; m++) if (on[m]) ids.Add(M.Id[m]);
                    k.SetValue("Metrics", string.Join(",", ids.ToArray()));
                    k.SetValue("Desktop", desktopOn ? 1 : 0, RegistryValueKind.DWord);
                    if (deskPos.HasValue) k.SetValue("DeskPos", deskPos.Value.X + "," + deskPos.Value.Y);
                }
            }
            catch { }
        }

        static string RunValue { get { return "\"" + Application.ExecutablePath + "\""; } }

        static bool AutostartOn()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("TrayMeter") != null;
            }
            catch { return false; }
        }

        static void SetAutostart(bool enable)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (enable) k.SetValue("TrayMeter", RunValue);
                    else k.DeleteValue("TrayMeter", false);
                }
            }
            catch { }
        }

        // If the exe was moved, point autostart at the new place.
        static void KeepAutostartPathFresh()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    string cur = k.GetValue("TrayMeter") as string;
                    if (cur != null && cur != RunValue) k.SetValue("TrayMeter", RunValue);
                }
            }
            catch { }
        }

        // Windows 11 keeps tray icon visibility in HKCU\Control Panel\NotifyIconSettings.
        // Each of our entries is set to "shown" exactly once; if the user hides one later, we leave it alone.
        void PromoteOwnIcons()
        {
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
                using (var mine = Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    if (root == null || mine == null) return;
                    var done = new List<string>((mine.GetValue("PromotedKeys") as string[]) ?? new string[0]);
                    string tail = "\\" + Path.GetFileName(Application.ExecutablePath);
                    bool changed = false;
                    foreach (string sub in root.GetSubKeyNames())
                    {
                        if (done.Contains(sub)) continue;
                        using (var k = root.OpenSubKey(sub, true))
                        {
                            if (k == null) continue;
                            string p = k.GetValue("ExecutablePath") as string;
                            if (p == null || !p.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) continue;
                            k.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                            done.Add(sub);
                            changed = true;
                        }
                    }
                    if (changed) mine.SetValue("PromotedKeys", done.ToArray(), RegistryValueKind.MultiString);
                }
            }
            catch { }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            placeTimer.Stop();
            promoteTimer.Stop();
            if (hook != IntPtr.Zero) PN.UnhookWinEvent(hook);
            if (desk != null) desk.Dispose();
            panel.Dispose();
            card.Dispose();
            foreach (var ni in icons) { ni.Visible = false; ni.Dispose(); }
            control.Visible = false; control.Dispose();
            for (int i = 0; i < M.Count; i++) if (hicon[i] != IntPtr.Zero) Native.DestroyIcon(hicon[i]);
            Native.DestroyIcon(logoHandle);
            base.ExitThreadCore();
        }
    }

    // ---------------------------------------------------------------- menu look (Windows 11-ish, follows light/dark)

    sealed class MenuColors : ProfessionalColorTable
    {
        readonly bool light;
        public MenuColors(bool light) { this.light = light; UseSystemColors = false; }
        Color Bg { get { return light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44); } }
        Color Hover { get { return light ? Color.FromArgb(232, 232, 232) : Color.FromArgb(61, 61, 61); } }
        Color Line { get { return light ? Color.FromArgb(222, 222, 222) : Color.FromArgb(70, 70, 70); } }
        public override Color ToolStripDropDownBackground { get { return Bg; } }
        public override Color ImageMarginGradientBegin { get { return Bg; } }
        public override Color ImageMarginGradientMiddle { get { return Bg; } }
        public override Color ImageMarginGradientEnd { get { return Bg; } }
        public override Color MenuBorder { get { return Line; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color SeparatorDark { get { return Line; } }
        public override Color SeparatorLight { get { return Line; } }
        public override Color CheckBackground { get { return Bg; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Hover; } }
    }

    sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        readonly bool light;
        public MenuRenderer(bool light) : base(new MenuColors(light)) { this.light = light; RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? (light ? Color.FromArgb(120, 120, 120) : Color.FromArgb(150, 150, 150))
                                          : (light ? Color.Black : Color.White);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = light ? Color.Black : Color.White;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, u = r.Height / 8f;
            Color c = !e.Item.Enabled ? Color.Gray : light ? Color.Black : Color.White;
            using (var pen = new Pen(c, Math.Max(1.5f, u * 0.9f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - 2.6f * u, cy), new PointF(cx - 0.8f * u, cy + 1.8f * u), new PointF(cx + 2.8f * u, cy - 2f * u) });
        }
    }

    // ---------------------------------------------------------------- extra modes

    static class Extras
    {
        // One picture of every view, drawn by the same code the app uses.
        public static void Preview(string path)
        {
            const float k = 1.75f;
            var h = History.Demo();
            var t = new Theme(false);
            bool[] three = { true, true, true, false, false }, five = { true, true, true, true, true };
            var slots = new List<Slot>();
            using (var panel3 = PanelPainter.Draw(k, PanelPainter.FullWidth(k, three), 70, h, three, t, -1, slots))
            using (var panel5 = PanelPainter.Draw(k, PanelPainter.FullWidth(k, five), 70, h, five, t, M.Disk, slots))
            using (var desk = DesktopPainter.Draw(k, h, five, t, true, M.Cpu, slots))
            {
                var tops = new List<Top>
                {
                    new Top { Name = "Browser", Value = 18.4, Text = "18%" },
                    new Top { Name = "Code editor", Value = 9.1, Text = "9,1%" },
                    new Top { Name = "Game", Value = 2.3, Text = "2,3%" }
                };
                using (var hover = HoverPainter.Draw(k, M.Cpu, tops.ConvertAll(delegate(Top x) { return new RowAnim { Name = x.Name, Value = x.Value, Y = tops.IndexOf(x), TargetY = tops.IndexOf(x), Alpha = 1, TargetAlpha = 1 }; }), true, DesktopWidget.Hint, new Theme(true)))
                {
                    int W = 1400, Hh = 1180;
                    using (var sheet = new Bitmap(W, Hh))
                    using (var g = Graphics.FromImage(sheet))
                    using (var titleF = new Font("Segoe UI Semibold", 22, GraphicsUnit.Pixel))
                    using (var noteF = new Font("Segoe UI", 15, GraphicsUnit.Pixel))
                    using (var ink = new SolidBrush(Color.FromArgb(30, 30, 30)))
                    using (var dim = new SolidBrush(Color.FromArgb(110, 110, 110)))
                    {
                        g.Clear(Color.White);
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        g.DrawString("TrayMeter — every view (demo data)", titleF, ink, 24, 16);

                        int y = 64;
                        g.DrawString("Taskbar, default: CPU · GPU · RAM", noteF, dim, 24, y);
                        Strip(g, 24, y + 24, W - 48, panel3);
                        y += 24 + 84 + 26;
                        g.DrawString("Taskbar, all 5 graphs (pointer on DISK)", noteF, dim, 24, y);
                        Strip(g, 24, y + 24, W - 48, panel5);
                        y += 24 + 84 + 26;

                        g.DrawString("Desktop widget (pointer on CPU) and the top-3 card", noteF, dim, 24, y);
                        var wall = new Rectangle(24, y + 24, W - 48, desk.Height + 120);
                        using (var lg = new LinearGradientBrush(wall, Color.FromArgb(46, 74, 120), Color.FromArgb(120, 70, 110), 20f)) g.FillRectangle(lg, wall);
                        g.DrawImageUnscaled(desk, wall.Left + 60, wall.Top + 60);
                        g.DrawImageUnscaled(hover, wall.Left + 60 + desk.Width + 50, wall.Top + 60);
                        y = wall.Bottom + 26;

                        g.DrawString("Tray icons: graphs with the name over them", noteF, dim, 24, y);
                        var trayBg = new Rectangle(24, y + 24, 420, 84);
                        using (var b = new SolidBrush(Color.FromArgb(28, 30, 34))) g.FillRectangle(b, trayBg);
                        int x = trayBg.Left + 24;
                        for (int m = 0; m < M.Count; m++)
                            using (var ic = Painter.Graph(28, m, h, t, GraphLabel.Overlay))
                            {
                                g.DrawImageUnscaled(ic, x, trayBg.Top + 28);
                                x += 56;
                            }
                        sheet.Save(path, ImageFormat.Png);
                    }
                }
            }
        }

        static void Strip(Graphics g, int x, int y, int w, Bitmap panel)
        {
            using (var b = new SolidBrush(Color.FromArgb(28, 30, 34))) g.FillRectangle(b, x, y, w, 84);
            g.DrawImageUnscaled(panel, x + 300, y + (84 - panel.Height) / 2);
        }

        // The TrayMeter logo: three bars on a dark circle.
        public static Bitmap Logo(int s)
        {
            var h = new History();
            h.Set(M.Cpu, 55, 0); h.Set(M.Gpu, 80, 0); h.Set(M.Ram, 35, 0);
            bool[] three = { true, true, true, false, false };
            var b = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            using (var bars = Painter.Bars(s, h, three, new Theme(false)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(32, 34, 40)))
                    g.FillEllipse(bg, -s * 0.05f, -s * 0.05f, s * 1.1f, s * 1.1f);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImage(bars, new Rectangle(s / 5, s / 5, s - 2 * (s / 5), s - 2 * (s / 5)));
            }
            return b;
        }

        // App icon: the logo as a multi-size .ico (PNG entries).
        public static void Ico(string path)
        {
            int[] sizes = { 16, 24, 32, 48, 256 };
            var h = new History();
            h.Set(M.Cpu, 55, 0); h.Set(M.Gpu, 80, 0); h.Set(M.Ram, 35, 0);
            bool[] three = { true, true, true, false, false };
            var pngs = new List<byte[]>();
            foreach (int s in sizes)
            {
                using (var b = new Bitmap(s, s, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(b))
                using (var bars = Painter.Bars(s, h, three, new Theme(false)))
                using (var ms = new MemoryStream())
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var bg = new SolidBrush(Color.FromArgb(32, 34, 40)))
                        g.FillEllipse(bg, -s * 0.05f, -s * 0.05f, s * 1.1f, s * 1.1f);
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(bars, new Rectangle(s / 5, s / 5, s - 2 * (s / 5), s - 2 * (s / 5)));
                    b.Save(ms, ImageFormat.Png);
                    pngs.Add(ms.ToArray());
                }
            }
            using (var f = new BinaryWriter(File.Create(path)))
            {
                f.Write((short)0); f.Write((short)1); f.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)0); f.Write((byte)0);
                    f.Write((short)1); f.Write((short)32);
                    f.Write(pngs[i].Length); f.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) f.Write(p);
            }
        }

        // README pictures, drawn by the same code the app uses (demo data, no real desktop).
        public static void Art(string dir)
        {
            Directory.CreateDirectory(dir);
            const float k = 1.75f;
            var h = History.Demo();
            var dark = new Theme(false);
            bool[] five = { true, true, true, true, true }, three = { true, true, true, false, false };
            var slots = new List<Slot>();
            var tops = new List<RowAnim>
            {
                new RowAnim { Name = "Browser", Value = 11.6, Y = 0, TargetY = 0, Alpha = 1, TargetAlpha = 1 },
                new RowAnim { Name = "Code editor", Value = 6.2, Y = 1, TargetY = 1, Alpha = 1, TargetAlpha = 1 },
                new RowAnim { Name = "Game", Value = 2.4, Y = 2, TargetY = 2, Alpha = 1, TargetAlpha = 1 }
            };
            using (var logo = Logo(256)) logo.Save(Path.Combine(dir, "logo.png"), ImageFormat.Png);

            // hero: the panel on a taskbar, the top-3 card above the CPU graph
            int W = 1600, H = 500, bar = 84;
            using (var bmp = new Bitmap(W, H))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Wallpaper(g, new Rectangle(0, 0, W, H));
                using (var tb = new SolidBrush(Color.FromArgb(240, 30, 31, 34))) g.FillRectangle(tb, 0, H - bar, W, bar);
                using (var line = new Pen(Color.FromArgb(36, 255, 255, 255))) g.DrawLine(line, 0, H - bar, W, H - bar);
                using (var panel = PanelPainter.Draw(k, PanelPainter.FullWidth(k, five), 70, h, five, dark, M.Cpu, slots))
                {
                    int px = 64, py = H - bar + (bar - panel.Height) / 2;
                    g.DrawImageUnscaled(panel, px, py);
                    Rectangle cpu = slots[0].R;
                    using (var card = HoverPainter.Draw(k, M.Cpu, tops, true, TaskbarPanel.Hint, dark))
                        g.DrawImageUnscaled(card, Math.Max(24, px + cpu.X + cpu.Width / 2 - card.Width / 2), H - bar - card.Height - 16);
                }
                // right side: compact cards by the tray
                var right = new List<Slot>();
                for (int i = 0; i < 3; i++) right.Add(new Slot { M = i, R = new Rectangle(i * 56, 0, 56, bar) });
                using (var compact = PanelPainter.DrawOnSlots(k, 168, bar, right, h, dark, -1, slots))
                    g.DrawImageUnscaled(compact, W - 168 - 220, H - bar);
                using (var f = new Font("Segoe UI", 22, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Color.FromArgb(200, 255, 255, 255)))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Far };
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.DrawString(DateTime.Now.ToString("HH:mm"), f, b, new RectangleF(W - 200, H - bar + 14, 170, 30), sf);
                }
                bmp.Save(Path.Combine(dir, "hero.png"), ImageFormat.Png);
            }

            // desktop widget on a wallpaper
            using (var w = DesktopPainter.Draw(k, h, five, dark, false, -1, slots))
            using (var bmp = new Bitmap(w.Width + 120, w.Height + 120))
            using (var g = Graphics.FromImage(bmp))
            {
                Wallpaper(g, new Rectangle(0, 0, bmp.Width, bmp.Height));
                g.DrawImageUnscaled(w, 60, 60);
                bmp.Save(Path.Combine(dir, "desktop.png"), ImageFormat.Png);
            }

            // compact cards (taskbar, by the tray) and the small tray icons
            using (var bmp = new Bitmap(560, 220))
            using (var g = Graphics.FromImage(bmp))
            {
                Wallpaper(g, new Rectangle(0, 0, bmp.Width, bmp.Height));
                using (var tb = new SolidBrush(Color.FromArgb(240, 30, 31, 34))) { g.FillRectangle(tb, 0, 20, 560, bar); g.FillRectangle(tb, 0, 120, 560, bar); }
                var right = new List<Slot>();
                for (int i = 0; i < 5; i++) right.Add(new Slot { M = i, R = new Rectangle(i * 56, 0, 56, bar) });
                using (var compact = PanelPainter.DrawOnSlots(k, 280, bar, right, h, dark, -1, slots))
                    g.DrawImageUnscaled(compact, 140, 20);
                for (int i = 0; i < 5; i++)
                    using (var ic = Painter.Graph(28, i, h, dark, GraphLabel.Band))
                        g.DrawImageUnscaled(ic, 140 + 14 + i * 56, 120 + 28);
                bmp.Save(Path.Combine(dir, "compact.png"), ImageFormat.Png);
            }
        }

        static void Wallpaper(Graphics g, Rectangle r)
        {
            using (var lg = new LinearGradientBrush(r, Color.FromArgb(22, 36, 70), Color.FromArgb(84, 44, 96), 20f)) g.FillRectangle(lg, r);
            using (var glow = new GraphicsPath())
            {
                glow.AddEllipse(r.Width * 0.55f, -r.Height * 0.4f, r.Width * 0.7f, r.Height * 1.3f);
                using (var pb = new PathGradientBrush(glow) { CenterColor = Color.FromArgb(70, 120, 170, 255), SurroundColors = new[] { Color.FromArgb(0, 120, 170, 255) } })
                    g.FillPath(pb, glow);
            }
        }

        // Where the time goes: CPU time of each part, averaged over 20 one-second ticks.
        public static void Bench(string path)
        {
            var m = new Metrics(); var h = new History(); var ps = new ProcStats();
            var cpu = new double[4];
            var me = Process.GetCurrentProcess();
            Func<double> now = delegate { me.Refresh(); return me.TotalProcessorTime.TotalMilliseconds; };
            var t = new Theme(false); bool[] three = { true, true, true, false, false }; var slots = new List<Slot>();
            for (int i = 0; i < 21; i++)
            {
                Thread.Sleep(1000);
                double a = now(); m.Sample(); double b = now(); h.Push(m); ps.Sample(m.GpuByPid, false); double c = now();
                ps.Top3(M.Cpu); ps.Top3(M.Gpu); double d = now();
                using (var bmp = PanelPainter.Draw(1.75f, PanelPainter.FullWidth(1.75f, three), 70, h, three, t, -1, slots)) { }
                using (var bmp = DesktopPainter.Draw(1.75f, h, three, t, false, -1, slots)) { }
                double e = now();
                if (i == 0) continue;
                cpu[0] += b - a; cpu[1] += c - b; cpu[2] += d - c; cpu[3] += e - d;
            }
            File.WriteAllText(path, string.Format("per tick (ms CPU): counters {0:0.0}, per-program {1:0.0}, top-3 {2:0.0}, drawing {3:0.0}",
                cpu[0] / 20, cpu[1] / 20, cpu[2] / 20, cpu[3] / 20));
        }

        // Self-check: log readings and top-3 lists once a second.
        public static void Sample(int n, string path)
        {
            var m = new Metrics();
            var h = new History();
            var ps = new ProcStats();
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++)
            {
                Thread.Sleep(1000);
                m.Sample();
                h.Push(m);
                ps.Sample(m.GpuByPid, true);
                sb.AppendFormat("{0:HH:mm:ss} cpu={1:0.0} gpu={2:0.0} ram={3:0.0} disk R={4:0.00} W={5:0.00} MB/s net down={6:0.00} up={7:0.00} Mbit/s\r\n",
                    DateTime.Now, m.Cpu, m.Gpu, m.Ram, m.DiskRead, m.DiskWrite, m.NetDown, m.NetUp);
                if (i == n - 1)
                    for (int x = 0; x < M.Count; x++)
                    {
                        sb.Append("  ").Append(ProcStats.HeaderFor(x)).Append(": ");
                        foreach (var t in ps.Top3(x)) sb.Append(t.Name).Append(" ").Append(t.Text).Append(" | ");
                        sb.Append("\r\n");
                    }
                File.WriteAllText(path, sb.ToString());
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try { Native.SetProcessDPIAware(); } catch { }

            if (args.Length >= 2 && args[0] == "--preview") { Extras.Preview(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--ico") { Extras.Ico(args[1]); return; }
            if (args.Length >= 3 && args[0] == "--sample") { Extras.Sample(int.Parse(args[1]), args[2]); return; }
            if (args.Length >= 2 && args[0] == "--art") { Extras.Art(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--bench") { Extras.Bench(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--hoverdemo") { HoverDemo.Frames(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--icons")
            {
                IntPtr def = PN.FindWindowEx(DesktopIcons.DesktopHost(), IntPtr.Zero, "SHELLDLL_DefView", null);
                var sb = new StringBuilder();
                foreach (var r in DesktopIcons.ReadIcons(PN.FindWindowEx(def, IntPtr.Zero, "SysListView32", null))) sb.AppendLine(r.ToString());
                File.WriteAllText(args[1], sb.ToString());
                return;
            }
            if (args.Length >= 1 && args[0] == "--exit")
            {
                try { using (var e = EventWaitHandle.OpenExisting(@"Local\TrayMeter.Exit")) e.Set(); } catch { }
                return;
            }

            bool first;
            using (var mutex = new Mutex(true, @"Local\TrayMeter.SingleInstance", out first))
            {
                if (!first) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}