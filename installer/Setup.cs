// TrayMeter setup: per-user install, no admin rights, Windows 10 and 11.
//   TrayMeter-Setup.exe                  install (window)
//   TrayMeter-Setup.exe /S               silent install (autostart on, launches the app)
//   TrayMeter-Setup.exe /uninstall [/S]  remove (Settings > Apps runs this from the install folder)
// Test switches: /dir=<folder> /id=<name> /nolaunch /noclose /noautostart

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("TrayMeter Setup")]
[assembly: AssemblyDescription("Installs TrayMeter for the current user")]
[assembly: AssemblyProduct("TrayMeter")]
[assembly: AssemblyCompany("Watcher3056")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Max Toka. MIT License.")]
[assembly: AssemblyVersion("1.2.1.0")]
[assembly: AssemblyFileVersion("1.2.1.0")]
[assembly: AssemblyInformationalVersion("1.2.1")]

namespace TrayMeterSetup
{
    static class Setup
    {
        public const string Version = "1.2.1";
        public const string RepoUrl = "https://github.com/Watcher3056/TrayMeter";
        public static string Id = "TrayMeter";
        public static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "TrayMeter");
        public static bool Silent, NoLaunch, NoClose, NoAutostart;

        static string Exe { get { return Path.Combine(Dir, "TrayMeter.exe"); } }
        static string Uninstaller { get { return Path.Combine(Dir, "Uninstall.exe"); } }
        static string Shortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Id + ".lnk"); } }
        static string UninstallKey { get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Id; } }
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            bool uninstall = false;
            foreach (string raw in args)
            {
                string a = raw.Trim();
                string low = a.ToLowerInvariant();
                if (low == "/s" || low == "/silent" || low == "-s") Silent = true;
                else if (low == "/uninstall" || low == "-uninstall") uninstall = true;
                else if (low == "/nolaunch") NoLaunch = true;
                else if (low == "/noclose") NoClose = true;
                else if (low == "/noautostart") NoAutostart = true;
                else if (low.StartsWith("/dir=")) Dir = Path.GetFullPath(a.Substring(5).Trim('"'));
                else if (low.StartsWith("/id=")) Id = a.Substring(4).Trim('"');
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                if (uninstall) return Uninstall();
                if (Silent) { Install(!NoAutostart, !NoLaunch); return 0; }
                Application.Run(new SetupForm());
                return 0;
            }
            catch (Exception ex)
            {
                if (!Silent) MessageBox.Show("Something went wrong: " + ex.Message, "TrayMeter", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        public static bool AlreadyInstalled
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(UninstallKey)) return k != null; }
        }

        public static bool AutostartOn
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k == null || k.GetValue(Id) != null || !AlreadyInstalled; }
        }

        public static void Install(bool autostart, bool launch)
        {
            CloseRunning();
            Directory.CreateDirectory(Dir);

            // the app itself travels inside this setup
            using (Stream src = Assembly.GetExecutingAssembly().GetManifestResourceStream("TrayMeter.exe"))
            {
                if (src == null) throw new InvalidOperationException("TrayMeter.exe is missing from the installer");
                WriteFile(Exe, src);
            }
            string self = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(Uninstaller), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, Uninstaller, true);

            MakeShortcut(Shortcut, Exe, "CPU, GPU, RAM, disk and network load");

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Id == "TrayMeter" ? "TrayMeter" : Id);
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "Watcher3056");
                k.SetValue("DisplayIcon", Exe + ",0");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Uninstaller + "\" /uninstall" + TestArgs());
                k.SetValue("QuietUninstallString", "\"" + Uninstaller + "\" /uninstall /S" + TestArgs());
                k.SetValue("URLInfoAbout", RepoUrl);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                long bytes = new FileInfo(Exe).Length + new FileInfo(Uninstaller).Length;
                k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
            }

            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (autostart) k.SetValue(Id, "\"" + Exe + "\"");
                else k.DeleteValue(Id, false);
            }

            if (launch) Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Dir, UseShellExecute = true });
        }

        static string TestArgs()
        {
            return Id == "TrayMeter" ? "" : " /id=\"" + Id + "\" /dir=\"" + Dir + "\" /noclose";
        }

        static int Uninstall()
        {
            if (!Silent && MessageBox.Show("Remove TrayMeter from this computer?", "TrayMeter",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
            CloseRunning();
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue(Id, false);
            try { if (File.Exists(Shortcut)) File.Delete(Shortcut); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + Id, false); } catch { }   // app settings
            try { if (File.Exists(Exe)) File.Delete(Exe); } catch { }
            RemoveFolder();

            if (!Silent) MessageBox.Show("TrayMeter has been removed.", "TrayMeter", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        // This uninstaller usually runs from the folder it removes. A running program can't be deleted,
        // but it can be moved: it steps out to the temp folder (which Windows clears), then the folder goes.
        static void RemoveFolder()
        {
            try { Environment.CurrentDirectory = Path.GetTempPath(); } catch { }
            string self = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            string dir = Path.GetFullPath(Dir).TrimEnd('\\') + "\\";
            if (self.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                try { File.Move(self, Path.Combine(Path.GetTempPath(), "TrayMeter-uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe")); } catch { }
            try { Directory.Delete(Dir, true); } catch { }
        }

        // Ask a running TrayMeter to close cleanly (it listens for this signal), then make sure it's gone.
        static void CloseRunning()
        {
            if (NoClose) return;
            try { using (var e = EventWaitHandle.OpenExisting(@"Local\TrayMeter.Exit")) e.Set(); } catch { }
            var until = DateTime.Now.AddSeconds(5);
            while (DateTime.Now < until && Process.GetProcessesByName("TrayMeter").Length > 0) Thread.Sleep(200);
            foreach (var p in Process.GetProcessesByName("TrayMeter"))
                try { p.Kill(); p.WaitForExit(2000); } catch { }
        }

        static void WriteFile(string path, Stream src)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var dst = File.Create(path)) src.CopyTo(dst);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 10) throw;
                    Thread.Sleep(300);   // the old copy may still be closing
                    src.Position = 0;
                }
            }
        }

        static void MakeShortcut(string lnkPath, string target, string description)
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetPath(target);
                link.SetWorkingDirectory(Path.GetDirectoryName(target));
                link.SetDescription(description);
                link.SetIconLocation(target, 0);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(lnkPath, true);
            }
            finally { Marshal.ReleaseComObject(link); }
        }

        // The Windows shell's own shortcut object (IShellLink).
        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr findData, int flags);
            void GetIDList(out IntPtr idl);
            void SetIDList(IntPtr idl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int show);
            void SetShowCmd(int show);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string rel, int reserved);
            void Resolve(IntPtr hwnd, int flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        public static bool AppsLight()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return !(v is int) || (int)v != 0;
                }
            }
            catch { return true; }
        }
    }

    // A small, clean setup window that follows the Windows light/dark setting.
    sealed class SetupForm : Form
    {
        readonly float k;
        readonly bool light = Setup.AppsLight();
        readonly CheckBox autostart = new CheckBox(), launch = new CheckBox();
        readonly Button go = new Button(), cancel = new Button();
        readonly Label title = new Label(), subtitle = new Label(), note = new Label();
        bool done;

        Color Bg { get { return light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(32, 32, 32); } }
        Color Ink { get { return light ? Color.FromArgb(26, 26, 26) : Color.White; } }
        Color Dim { get { return light ? Color.FromArgb(96, 96, 96) : Color.FromArgb(170, 170, 170); } }
        static readonly Color Accent = Color.FromArgb(0, 103, 192);

        public SetupForm()
        {
            using (var g = CreateGraphics()) k = g.DpiX / 96f;
            Text = "TrayMeter Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Bg;
            ClientSize = new Size(S(460), S(300));
            Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            bool update = Setup.AlreadyInstalled;
            Place(title, update ? "Update TrayMeter to " + Setup.Version : "TrayMeter " + Setup.Version, S(104), S(26), S(340), S(34),
                  new Font("Segoe UI Semibold", 17f), Ink);
            Place(subtitle, "CPU, GPU, RAM, disk and network load —\non your taskbar, in the tray, on the desktop.", S(104), S(62), S(340), S(44),
                  Font, Dim);

            Check(autostart, "Start with Windows", S(32), S(132), Setup.AutostartOn);
            Check(launch, "Launch when done", S(32), S(162), true);
            Place(note, "Folder: %LOCALAPPDATA%\\Programs\\TrayMeter · no admin rights needed.\nUninstall any time in Settings → Apps.",
                  S(32), S(198), S(410), S(44), new Font("Segoe UI", 8.5f), Dim);

            Btn(go, update ? "Update" : "Install", S(232), S(252), true);
            Btn(cancel, "Cancel", S(346), S(252), false);
            go.Click += delegate { if (done) Close(); else DoInstall(); };
            cancel.Click += delegate { Close(); };
            AcceptButton = go;
            CancelButton = cancel;
        }

        int S(float v) { return (int)Math.Round(v * k); }

        void Place(Label l, string text, int x, int y, int w, int h, Font f, Color c)
        {
            l.Text = text; l.Font = f; l.ForeColor = c; l.BackColor = Color.Transparent;
            l.SetBounds(x, y, w, h);
            Controls.Add(l);
        }

        void Check(CheckBox c, string text, int x, int y, bool value)
        {
            c.Text = text; c.Checked = value; c.ForeColor = Ink; c.BackColor = Color.Transparent;
            c.SetBounds(x, y, S(380), S(26));
            Controls.Add(c);
        }

        void Btn(Button b, string text, int x, int y, bool primary)
        {
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.SetBounds(x, y, S(104), S(32));
            b.BackColor = primary ? Accent : (light ? Color.FromArgb(232, 232, 232) : Color.FromArgb(58, 58, 58));
            b.ForeColor = primary ? Color.White : Ink;
            b.FlatAppearance.BorderSize = 0;
            b.Cursor = Cursors.Hand;
            Controls.Add(b);
        }

        void DoInstall()
        {
            go.Enabled = cancel.Enabled = false;
            UseWaitCursor = true;
            try
            {
                Setup.Install(autostart.Checked, launch.Checked);
                done = true;
                title.Text = "All set!";
                subtitle.Text = launch.Checked ? "TrayMeter is running — look at your taskbar.\nRight-click it for settings, click for Task Manager."
                                               : "TrayMeter is installed. Find it in the Start menu.";
                autostart.Visible = launch.Visible = false;
                note.Text = "Tips and help: " + Setup.RepoUrl;
                note.Top = S(140);
                go.Text = "Close";
                go.Enabled = true;
                cancel.Visible = false;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not install: " + ex.Message, "TrayMeter", MessageBoxButtons.OK, MessageBoxIcon.Error);
                go.Enabled = cancel.Enabled = true;
            }
            finally { UseWaitCursor = false; }
        }

        // The logo: three load bars on a dark circle.
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = S(30), y = S(26), d = S(60);
            using (var b = new SolidBrush(Color.FromArgb(32, 34, 40))) g.FillEllipse(b, x, y, d, d);
            Color[] c = { Color.FromArgb(76, 194, 255), Color.FromArgb(108, 203, 95), Color.FromArgb(196, 146, 255) };
            float[] v = { 0.55f, 0.8f, 0.4f };
            float bw = d * 0.15f, gap = d * 0.06f, total = 3 * bw + 2 * gap, bx = x + (d - total) / 2, by = y + d * 0.22f, bh = d * 0.56f;
            for (int i = 0; i < 3; i++)
            {
                float px = bx + i * (bw + gap);
                using (var tb = new SolidBrush(Color.FromArgb(55, 255, 255, 255))) g.FillRectangle(tb, px, by, bw, bh);
                using (var fb = new SolidBrush(c[i])) g.FillRectangle(fb, px, by + bh * (1 - v[i]), bw, bh * v[i]);
            }
        }
    }
}
