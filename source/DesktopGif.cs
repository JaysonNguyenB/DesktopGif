// DesktopGif - floats animated GIFs on the desktop. Everything is controlled by
// right-clicking the GIF; there is no window frame, taskbar button or tray icon.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DesktopGif")]
[assembly: AssemblyProduct("DesktopGif")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace DesktopGif
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Windows passes this when it starts the app at sign-in: never pop up a dialog then.
            bool atSignIn = args.Length > 0 && args[0] == StartWithWindows.Flag;
            if (atSignIn) args = new string[0];

            bool first;
            using (var mutex = new Mutex(true, "DesktopGif.SingleInstance" + Host.InstanceSuffix, out first))
            {
                if (!first)
                {
                    if (!atSignIn) Host.SendToRunningInstance(args);
                    return;
                }
                var host = new Host();
                host.Show();
                host.Start(args, atSignIn);
                if (host.HasGifs) Application.Run();
                GC.KeepAlive(mutex);
            }
        }
    }

    /// <summary>
    /// Invisible 1x1 window. Owns the file dialogs, takes keyboard focus while a menu is open,
    /// receives messages from a second launch, and keeps every GIF in its chosen layer.
    /// </summary>
    class Host : Form
    {
        // Lets a test copy run without touching the real settings or running instance.
        static readonly string TestState = Environment.GetEnvironmentVariable("DESKTOPGIF_STATE");
        public static readonly string InstanceSuffix = string.IsNullOrEmpty(TestState) ? "" : ".test";
        static readonly string Caption = "DesktopGif.Host" + InstanceSuffix;

        readonly List<GifWindow> gifs = new List<GifWindow>();
        readonly System.Windows.Forms.Timer layerTimer = new System.Windows.Forms.Timer();
        readonly NativeWindow sentinel = new NativeWindow();
        Native.WinEventProc hookProc;
        IntPtr hook;
        bool layersSuspended;

        public Host()
        {
            Text = Caption;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
            Opacity = 0;
            TopMost = true;
        }

        public bool HasGifs { get { return gifs.Count > 0; } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        // ---------- start-up and saved state ----------

        public void Start(string[] args, bool atSignIn)
        {
            // The sentinel is never shown. It sits just above the desktop, so if the desktop is
            // ever above it, the user has pressed Win+D / "Show desktop".
            sentinel.CreateHandle(new CreateParams { Caption = "DesktopGif.Sentinel", ExStyle = Native.WS_EX_TOOLWINDOW });
            Native.SetWindowPos(sentinel.Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_ZONLY);

            hookProc = delegate { UpdateLayers(); };
            hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, hookProc, 0, 0, 0);
            layerTimer.Interval = 400;
            layerTimer.Tick += delegate { UpdateLayers(); };
            layerTimer.Start();

            StartWithWindows.RefreshPath();
            LoadState();
            foreach (string path in args) AddGif(path, null);
            if (gifs.Count == 0 && !atSignIn)
            {
                string path = PickFile();
                if (path != null) AddGif(path, null);
            }
        }

        static string StatePath
        {
            get
            {
                if (!string.IsNullOrEmpty(TestState)) return TestState;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DesktopGif", "gifs.txt");
            }
        }

        void LoadState()
        {
            string[] lines;
            try { lines = File.ReadAllLines(StatePath); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            // Saved top-most first; create bottom-most first so the stacking is preserved.
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string[] f = lines[i].Split('\t');
                int x, y, w;
                Layer layer;
                if (f.Length < 6 || !File.Exists(f[0]) || !TryInt(f[1], out x) || !TryInt(f[2], out y)
                    || !TryInt(f[3], out w) || !Enum.TryParse(f[4], out layer)) continue;
                try
                {
                    var g = new GifWindow(this, f[0]);
                    g.Layer = layer;
                    g.AnchorApp = f[5];
                    g.Place(new Point(x, y), w);
                    Register(g);
                }
                catch (Exception e) { if (!IsBadImage(e)) throw; }
            }
        }

        static bool TryInt(string s, out int v)
        {
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        }

        public void SaveState()
        {
            var order = Native.ZOrder();
            var sorted = new List<GifWindow>(gifs);
            sorted.Sort((a, b) => order.IndexOf(a.Handle).CompareTo(order.IndexOf(b.Handle)));
            var sb = new StringBuilder();
            foreach (GifWindow g in sorted)
                sb.AppendLine(string.Join("\t", new[] {
                    g.FilePath,
                    g.Home.X.ToString(CultureInfo.InvariantCulture),
                    g.Home.Y.ToString(CultureInfo.InvariantCulture),
                    g.Width.ToString(CultureInfo.InvariantCulture),
                    "" + g.Layer,
                    g.AnchorApp ?? "" }));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath));
                File.WriteAllText(StatePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (IOException) { }                  // not remembering the layout is not worth an error box
            catch (UnauthorizedAccessException) { }
        }

        // ---------- adding / removing ----------

        public static bool IsBadImage(Exception e)
        {
            return e is ArgumentException || e is ExternalException || e is IOException
                || e is UnauthorizedAccessException || e is OutOfMemoryException;
        }

        public void ShowLoadError(string path)
        {
            layersSuspended = true;
            Bounds = new Rectangle(Cursor.Position, new Size(1, 1));
            MessageBox.Show(this, "This file couldn't be opened as a GIF:\n\n" + path, "DesktopGif",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Location = new Point(-32000, -32000);
            layersSuspended = false;
        }

        public string PickFile()
        {
            IntPtr previous = Native.GetForegroundWindow();
            layersSuspended = true;
            Bounds = new Rectangle(Cursor.Position, new Size(1, 1));   // dialog opens on the screen in use
            try
            {
                Native.SetForegroundWindow(Handle);
                using (var d = new OpenFileDialog())
                {
                    d.Title = "Choose a GIF";
                    d.Filter = "GIF images (*.gif)|*.gif|All files (*.*)|*.*";
                    return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
                }
            }
            finally
            {
                Location = new Point(-32000, -32000);
                if (Native.GetForegroundWindow() == Handle) Native.SetForegroundWindow(previous);
                layersSuspended = false;
            }
        }

        public void AddGif(string path, GifWindow near)
        {
            GifWindow g;
            try { g = new GifWindow(this, Path.GetFullPath(path)); }
            catch (Exception e)
            {
                if (!IsBadImage(e) && !(e is NotSupportedException)) throw;
                ShowLoadError(path);
                return;
            }
            Rectangle area = Screen.FromPoint(near != null ? near.Location : Cursor.Position).WorkingArea;
            // Natural size, but never more than half the screen to begin with.
            double fit = Math.Min(1.0, Math.Min(area.Width * 0.5 / g.NaturalSize.Width, area.Height * 0.5 / g.NaturalSize.Height));
            Size size = g.SizeForWidth((int)Math.Round(g.NaturalSize.Width * fit));
            Point at = near != null
                ? new Point(near.Left + 40, near.Top + 40)
                : new Point(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2);
            g.Layer = Layer.Front;
            g.Place(at, size.Width);
            Register(g);
            SaveState();
        }

        void Register(GifWindow g)
        {
            gifs.Add(g);
            g.Show();
            if (g.Layer == Layer.Above) Native.PlaceTopOfNormal(g.Handle);
            ApplyLayer(g, Native.ZOrder());
        }

        public void SetStartWithWindows(bool on)
        {
            try { StartWithWindows.Set(on); }
            catch (Exception e)
            {
                if (!(e is UnauthorizedAccessException) && !(e is System.Security.SecurityException) && !(e is IOException)) throw;
                MessageBox.Show("Windows didn't allow this setting to be changed:\n\n" + e.Message, "DesktopGif",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            SaveState();
        }

        public void Remove(GifWindow g)
        {
            gifs.Remove(g);
            g.Close();
            g.Dispose();
            SaveState();
            if (gifs.Count == 0) Quit();
        }

        public void Quit()
        {
            if (gifs.Count > 0) SaveState();
            layerTimer.Stop();
            if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
            hook = IntPtr.Zero;
            foreach (GifWindow g in gifs.ToArray()) { g.Close(); g.Dispose(); }
            sentinel.DestroyHandle();
            Application.Exit();
        }

        // ---------- layering ----------

        /// <summary>True for ordinary application windows the user would think of as a layer.</summary>
        static bool IsAppWindow(IntPtr h)
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            if ((ex & (Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW)) != 0) return false;
            if (Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return false;
            if (Native.IsCloaked(h) || Native.IsShellClass(h)) return false;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r) || r.Right <= r.Left || r.Bottom <= r.Top) return false;
            return Native.GetWindowTextLength(h) > 0;
        }

        GifWindow GifFor(IntPtr h)
        {
            foreach (GifWindow g in gifs) if (g.Handle == h) return g;
            return null;
        }

        void UpdateLayers()
        {
            if (layersSuspended || gifs.Count == 0) return;
            List<IntPtr> z = Native.ZOrder();

            int desktop = z.FindIndex(Native.IsDesktopWindow);
            bool showingDesktop = desktop >= 0 && desktop < z.IndexOf(sentinel.Handle);

            foreach (GifWindow g in gifs.ToArray())
            {
                if (g.Layer != Layer.Front && showingDesktop)
                {
                    // "Show desktop" covers normal windows, so lift the GIF until it ends.
                    if (!Native.IsTopmost(g.Handle))
                        Native.SetWindowPos(g.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_ZONLY);
                    g.LiftedOverDesktop = true;
                    continue;
                }
                if (g.LiftedOverDesktop)
                {
                    g.LiftedOverDesktop = false;
                    Native.PlaceTopOfNormal(g.Handle);
                    z = Native.ZOrder();
                }
                if (ApplyLayer(g, z)) z = Native.ZOrder();
            }
        }

        /// <summary>Puts a GIF back where its layer says it belongs. Returns true if it had to move.</summary>
        bool ApplyLayer(GifWindow g, List<IntPtr> z)
        {
            IntPtr me = g.Handle;
            int mine = z.IndexOf(me);
            if (mine < 0) return false;

            if (g.Layer == Layer.Front)
            {
                if (Native.IsTopmost(me)) return false;
                Native.SetWindowPos(me, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_ZONLY);
                return true;
            }

            if (g.Layer == Layer.Back)
            {
                bool ok = !Native.IsTopmost(me);
                for (int i = mine + 1; ok && i < z.Count; i++) if (IsAppWindow(z[i])) ok = false;
                if (ok) return false;
                if (Native.IsTopmost(me)) Native.PlaceTopOfNormal(me);
                Native.SetWindowPos(me, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_ZONLY);
                return true;
            }

            // Layer.Above: stay directly in front of one particular application window.
            if (g.AnchorWindow == IntPtr.Zero || !Native.IsWindow(g.AnchorWindow)) g.AnchorWindow = FindAppWindow(g.AnchorApp, z);
            if (g.AnchorWindow == IntPtr.Zero || !IsAppWindow(g.AnchorWindow))
                return false;                       // app closed or minimised: stay put until it is back
            int target = z.IndexOf(g.AnchorWindow);
            bool settled = mine < target && !Native.IsTopmost(me);
            for (int i = mine + 1; settled && i < target; i++)
                if (Native.IsWindowVisible(z[i]) && !Native.IsCloaked(z[i]) && GifFor(z[i]) == null) settled = false;
            if (settled) return false;
            PlaceDirectlyAbove(me, g.AnchorWindow, z);
            return true;
        }

        static void PlaceDirectlyAbove(IntPtr me, IntPtr other, List<IntPtr> z)
        {
            int i = z.IndexOf(other) - 1;
            while (i >= 0 && z[i] == me) i--;
            bool topmostBand = Native.IsTopmost(other);
            if (i >= 0 && Native.IsTopmost(z[i]) == topmostBand)
            {
                if (!topmostBand && Native.IsTopmost(me)) Native.PlaceTopOfNormal(me);
                Native.SetWindowPos(me, z[i], 0, 0, 0, 0, Native.SWP_ZONLY);
            }
            else if (topmostBand) Native.SetWindowPos(me, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_ZONLY);
            else Native.PlaceTopOfNormal(me);
        }

        static IntPtr FindAppWindow(string app, List<IntPtr> z)
        {
            // Store apps all share one host process, so the name alone can't identify them.
            if (string.IsNullOrEmpty(app) || app == "ApplicationFrameHost") return IntPtr.Zero;
            foreach (IntPtr h in z)
                if (IsAppWindow(h) && Native.ProcessName(h) == app) return h;
            return IntPtr.Zero;
        }

        public void SetLayer(GifWindow g, Layer layer, IntPtr anchor)
        {
            g.Layer = layer;
            g.AnchorWindow = layer == Layer.Above ? anchor : IntPtr.Zero;
            g.AnchorApp = layer == Layer.Above ? Native.ProcessName(anchor) : "";
            g.LiftedOverDesktop = false;
            if (layer == Layer.Front)
                Native.SetWindowPos(g.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_ZONLY);
            else
                ApplyLayer(g, Native.ZOrder());
            SaveState();
        }

        static void CopyLayer(GifWindow from, GifWindow to)
        {
            to.Layer = from.Layer;
            to.AnchorWindow = from.AnchorWindow;
            to.AnchorApp = from.AnchorApp;
        }

        /// <summary>
        /// Windows (and other GIFs) overlapping this one, searched from its position up or down.
        /// Windows that don't overlap are skipped so every step makes a visible difference.
        /// </summary>
        IntPtr NextOverlapping(GifWindow g, List<IntPtr> z, int from, int step)
        {
            for (int i = from + step; i >= 0 && i < z.Count; i += step)
            {
                if (z[i] == g.Handle) continue;
                if (GifFor(z[i]) == null && !IsAppWindow(z[i])) continue;
                Native.RECT r;
                if (Native.GetWindowRect(z[i], out r) && r.ToRectangle().IntersectsWith(g.Bounds)) return z[i];
            }
            return IntPtr.Zero;
        }

        public void StepForward(GifWindow g)
        {
            List<IntPtr> z = Native.ZOrder();
            IntPtr next = NextOverlapping(g, z, z.IndexOf(g.Handle), -1);
            GifWindow other = GifFor(next);
            if (other != null)
            {
                CopyLayer(other, g);
                PlaceDirectlyAbove(g.Handle, next, z);
                SaveState();
            }
            else if (next != IntPtr.Zero) SetLayer(g, Layer.Above, next);
            else if (g.Layer != Layer.Front) SetLayer(g, Layer.Front, IntPtr.Zero);
        }

        public void StepBackward(GifWindow g)
        {
            List<IntPtr> z = Native.ZOrder();
            IntPtr next = NextOverlapping(g, z, z.IndexOf(g.Handle), +1);
            GifWindow other = GifFor(next);

            // Something of ours directly below in the same band: just swap with it.
            if (other != null && (g.Layer != Layer.Front || other.Layer == Layer.Front))
            {
                CopyLayer(other, g);
                Native.SetWindowPos(g.Handle, next, 0, 0, 0, 0, Native.SWP_ZONLY);
                SaveState();
                return;
            }
            // Leaving "always on top" is itself one step; otherwise pass below the next window.
            if (g.Layer != Layer.Front && next != IntPtr.Zero)
            {
                next = NextOverlapping(g, z, z.IndexOf(next), +1);
                other = GifFor(next);
            }
            if (next == IntPtr.Zero) SetLayer(g, Layer.Back, IntPtr.Zero);
            else if (other != null)
            {
                CopyLayer(other, g);
                PlaceDirectlyAbove(g.Handle, next, z);
                SaveState();
            }
            else SetLayer(g, Layer.Above, next);
        }

        public List<KeyValuePair<IntPtr, string>> AppWindows()
        {
            var list = new List<KeyValuePair<IntPtr, string>>();
            foreach (IntPtr h in Native.ZOrder())
                if (IsAppWindow(h)) list.Add(new KeyValuePair<IntPtr, string>(h, Native.WindowText(h)));
            return list;
        }

        // ---------- second launch ----------

        public static void SendToRunningInstance(string[] args)
        {
            IntPtr target = IntPtr.Zero;
            for (int i = 0; i < 20 && target == IntPtr.Zero; i++)
            {
                target = Native.FindWindow(null, Caption);
                if (target == IntPtr.Zero) Thread.Sleep(100);
            }
            if (target == IntPtr.Zero) return;
            var full = new List<string>();
            foreach (string a in args)
            {
                try { full.Add(Path.GetFullPath(a)); }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            byte[] data = Encoding.Unicode.GetBytes(string.Join("\n", full.ToArray()));
            IntPtr mem = Marshal.AllocHGlobal(data.Length + 1);
            Marshal.Copy(data, 0, mem, data.Length);
            var cds = new Native.COPYDATASTRUCT { dwData = (IntPtr)Native.COPYDATA_ID, cbData = data.Length, lpData = mem };
            IntPtr result;
            Native.SendMessageTimeout(target, Native.WM_COPYDATA, IntPtr.Zero, ref cds, 2, 3000, out result);
            Marshal.FreeHGlobal(mem);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_COPYDATA)
            {
                var cds = (Native.COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(Native.COPYDATASTRUCT));
                if (cds.dwData == (IntPtr)Native.COPYDATA_ID)
                {
                    string text = cds.cbData > 0 ? Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2) : "";
                    BeginInvoke((Action)delegate { OnSecondLaunch(text); });
                    m.Result = (IntPtr)1;
                    return;
                }
            }
            base.WndProc(ref m);
            // A monitor was connected, removed or woke up: GIFs that live on it can go back.
            if (m.Msg == Native.WM_DISPLAYCHANGE)
                BeginInvoke((Action)delegate { foreach (GifWindow g in gifs.ToArray()) g.ReturnHome(); });
        }

        void OnSecondLaunch(string text)
        {
            if (text.Length > 0)
            {
                foreach (string p in text.Split('\n')) AddGif(p, null);
                return;
            }
            // Opened again with nothing to add: rescue GIFs that are buried or off-screen.
            foreach (GifWindow g in gifs.ToArray())
            {
                g.Place(g.Location, g.Width);
                SetLayer(g, Layer.Front, IntPtr.Zero);
            }
        }
    }

    /// <summary>The per-user "run at sign-in" entry, the same one Task Manager's Startup tab lists.</summary>
    static class StartWithWindows
    {
        public const string Flag = "--startup";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        static readonly string Name = "DesktopGif" + Host.InstanceSuffix;

        static string Command { get { return "\"" + Application.ExecutablePath + "\" " + Flag; } }

        static object Read(string key)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(key)) return k == null ? null : k.GetValue(Name);
        }

        public static bool Enabled
        {
            get
            {
                if (Read(RunKey) == null) return false;
                var approved = Read(ApprovedKey) as byte[];   // odd first byte = turned off in Task Manager
                return approved == null || approved.Length == 0 || (approved[0] & 1) == 0;
            }
        }

        public static void Set(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Name, Command);
                else k.DeleteValue(Name, false);
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                if (k != null) k.DeleteValue(Name, false);
        }

        /// <summary>If the exe was moved since the option was turned on, point the entry at it again.</summary>
        public static void RefreshPath()
        {
            try
            {
                var saved = Read(RunKey) as string;
                if (saved == null || saved == Command) return;
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true)) k.SetValue(Name, Command);
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }
    }

    enum Layer { Front, Above, Back }

    /// <summary>One GIF: a borderless per-pixel-alpha window that never takes focus.</summary>
    class GifWindow : Form
    {
        const int MinWidth = 24, MaxSide = 6000;
        const long CacheLimitBytes = 256L * 1024 * 1024;

        readonly Host host;
        Image image;
        MemoryStream imageData;
        FrameDimension dimension;
        int frameCount, frame;
        int[] delays;

        readonly System.Windows.Forms.Timer frameTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer settleTimer = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        double nextFrameAt;

        Dib[] cache;          // finished frames at the current size
        Dib scratch;          // used while resizing, or when the frames are too big to cache
        bool resizing;

        [Flags] enum Grip { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8, Move = 16 }
        Grip grip;
        Point dragStart;
        Rectangle dragBounds;

        public Layer Layer;
        public IntPtr AnchorWindow;          // the window this GIF stays in front of (Layer.Above)
        public string AnchorApp = "";  // its process name, to find it again later
        public bool LiftedOverDesktop;

        /// <summary>Where the user put it. Differs from Location only while that screen is missing.</summary>
        public Point Home { get; private set; }

        public string FilePath { get; private set; }
        public Size NaturalSize { get; private set; }

        public GifWindow(Host host, string path)
        {
            this.host = host;
            LoadImage(path);
            Text = "DesktopGif";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            frameTimer.Tick += delegate { Advance(); };
            settleTimer.Interval = 200;
            settleTimer.Tick += delegate
            {
                settleTimer.Stop();
                resizing = false;
                Present(Bounds);
                Home = Location;
                host.SaveState();
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        // ---------- loading and playback ----------

        void LoadImage(string path)
        {
            // Read into memory so the file on disk stays free to move or delete.
            var data = new MemoryStream(File.ReadAllBytes(path));
            Image img = Image.FromStream(data);
            var dim = new FrameDimension(img.FrameDimensionsList[0]);
            int count = Math.Max(1, img.GetFrameCount(dim));
            var ms = new int[count];
            byte[] raw = null;
            foreach (PropertyItem p in img.PropertyItems) if (p.Id == 0x5100) raw = p.Value;
            for (int i = 0; i < count; i++)
            {
                int d = raw != null && raw.Length >= i * 4 + 4 ? BitConverter.ToInt32(raw, i * 4) * 10 : 0;
                ms[i] = d <= 10 ? 100 : d;   // same rule browsers use for "no delay" GIFs
            }

            if (image != null) { image.Dispose(); imageData.Dispose(); }
            image = img; imageData = data; dimension = dim; frameCount = count; delays = ms;
            frame = 0;
            NaturalSize = img.Size;
            FilePath = path;
            nextFrameAt = clock.Elapsed.TotalMilliseconds + delays[0];
            DropCache();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Present(Bounds);
            ScheduleNext();
        }

        void ScheduleNext()
        {
            frameTimer.Stop();
            if (frameCount < 2) return;
            frameTimer.Interval = (int)Math.Max(1, Math.Min(60000, nextFrameAt - clock.Elapsed.TotalMilliseconds));
            frameTimer.Start();
        }

        void Advance()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (now + 2 >= nextFrameAt)
            {
                // After sleep or a long stall, resume rather than fast-forwarding.
                if (now - nextFrameAt > 1000) nextFrameAt = now;
                do
                {
                    frame = (frame + 1) % frameCount;
                    nextFrameAt += delays[frame];
                } while (nextFrameAt <= now);
                Present(Bounds);
            }
            ScheduleNext();
        }

        void DropCache()
        {
            if (cache != null) foreach (Dib d in cache) if (d != null) d.Dispose();
            cache = null;
        }

        /// <summary>Shows the current frame at the given position and size, in one atomic update.</summary>
        void Present(Rectangle b)
        {
            if (!IsHandleCreated || IsDisposed || b.Width < 1 || b.Height < 1) return;
            Dib dib;
            bool cacheable = !resizing && frameCount <= 1000 && (long)b.Width * b.Height * 4 * frameCount <= CacheLimitBytes;
            if (cacheable)
            {
                if (cache != null && (cache.Length != frameCount || cacheSize != b.Size)) DropCache();
                if (cache == null) { cache = new Dib[frameCount]; cacheSize = b.Size; }
                if (scratch != null) { scratch.Dispose(); scratch = null; }
                dib = cache[frame];
                if (dib == null) { dib = new Dib(b.Size); RenderInto(dib); cache[frame] = dib; }
            }
            else
            {
                DropCache();
                if (scratch != null && scratch.Size != b.Size) { scratch.Dispose(); scratch = null; }
                if (scratch == null) scratch = new Dib(b.Size);
                RenderInto(scratch);
                dib = scratch;
            }

            var pos = new Native.POINT { X = b.X, Y = b.Y };
            var size = new Native.SIZE { CX = b.Width, CY = b.Height };
            var src = new Native.POINT();
            var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref pos, ref size, dib.Dc, ref src, 0, ref blend, 2);
            UpdateBounds();   // WinForms is not told about size changes made this way
        }
        Size cacheSize;

        void RenderInto(Dib dib)
        {
            if (frameCount > 1) image.SelectActiveFrame(dimension, frame);
            using (var bmp = new Bitmap(dib.Size.Width, dib.Size.Height, dib.Size.Width * 4, PixelFormat.Format32bppPArgb, dib.Bits))
            using (Graphics g = Graphics.FromImage(bmp))
            using (var attrs = new ImageAttributes())
            {
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = dib.Size == NaturalSize ? InterpolationMode.NearestNeighbor
                    : resizing ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBicubic;
                attrs.SetWrapMode(WrapMode.TileFlipXY);   // avoids a faint border when scaling
                g.DrawImage(image, new Rectangle(Point.Empty, dib.Size), 0, 0, NaturalSize.Width, NaturalSize.Height,
                    GraphicsUnit.Pixel, attrs);
            }
            // Windows passes clicks straight through fully transparent pixels. Raising them to an
            // imperceptible 1/255 keeps the whole GIF grabbable, including its corners.
            int n = dib.Size.Width * dib.Size.Height;
            var px = new int[n];
            Marshal.Copy(dib.Bits, px, 0, n);
            for (int i = 0; i < n; i++) if ((px[i] & unchecked((int)0xFF000000)) == 0) px[i] = 0x01000000;
            Marshal.Copy(px, 0, dib.Bits, n);
        }

        // ---------- size and position ----------

        public Size SizeForWidth(int width)
        {
            double ratio = (double)NaturalSize.Height / NaturalSize.Width;
            double max = Math.Min(MaxSide, MaxSide / ratio);
            width = (int)Math.Max(Math.Min(MinWidth, max), Math.Min(max, width));
            return new Size(width, Math.Max(1, (int)Math.Round(width * ratio)));
        }

        /// <summary>Sets position and width, nudging it back if it would be off every screen.</summary>
        public void Place(Point at, int width)
        {
            Home = at;
            var b = new Rectangle(at, SizeForWidth(width));
            bool visible = false;
            foreach (Screen s in Screen.AllScreens)
            {
                Rectangle r = Rectangle.Intersect(s.WorkingArea, b);
                if (r.Width >= Math.Min(20, b.Width) && r.Height >= Math.Min(20, b.Height)) visible = true;
            }
            if (!visible)
            {
                Rectangle a = Screen.PrimaryScreen.WorkingArea;
                b.Location = new Point(a.Left + Math.Max(0, (a.Width - b.Width) / 2), a.Top + Math.Max(0, (a.Height - b.Height) / 2));
            }
            Bounds = b;
            Present(b);
        }

        public void ReturnHome()
        {
            if (grip == Grip.None && !resizing) Place(Home, Width);
        }

        void ResizeAboutCentre(double width)
        {
            Size s = SizeForWidth((int)Math.Round(width));
            Rectangle b = Bounds;
            if (s == b.Size) return;
            resizing = true;
            Present(new Rectangle(b.X + (b.Width - s.Width) / 2, b.Y + (b.Height - s.Height) / 2, s.Width, s.Height));
            settleTimer.Stop();
            settleTimer.Start();
        }

        Grip GripAt(Point p)
        {
            int corner = Math.Max(6, Math.Min(22, Math.Min(Width, Height) / 4));
            int edge = Math.Max(3, Math.Min(7, Math.Min(Width, Height) / 8));
            bool l = p.X < corner, r = p.X >= Width - corner, t = p.Y < corner, b = p.Y >= Height - corner;
            if (t && l) return Grip.Top | Grip.Left;
            if (t && r) return Grip.Top | Grip.Right;
            if (b && l) return Grip.Bottom | Grip.Left;
            if (b && r) return Grip.Bottom | Grip.Right;
            if (p.X < edge) return Grip.Left;
            if (p.X >= Width - edge) return Grip.Right;
            if (p.Y < edge) return Grip.Top;
            if (p.Y >= Height - edge) return Grip.Bottom;
            return Grip.Move;
        }

        static Cursor CursorFor(Grip g)
        {
            switch (g)
            {
                case Grip.Left: case Grip.Right: return Cursors.SizeWE;
                case Grip.Top: case Grip.Bottom: return Cursors.SizeNS;
                case Grip.Top | Grip.Left: case Grip.Bottom | Grip.Right: return Cursors.SizeNWSE;
                case Grip.Top | Grip.Right: case Grip.Bottom | Grip.Left: return Cursors.SizeNESW;
                default: return Cursors.Default;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            grip = GripAt(e.Location);
            dragStart = PointToScreen(e.Location);
            dragBounds = Bounds;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (grip == Grip.None)
            {
                Cursor c = CursorFor(GripAt(e.Location));
                if (Cursor != c) Cursor = c;
                return;
            }
            Point now = PointToScreen(e.Location);
            int dx = now.X - dragStart.X, dy = now.Y - dragStart.Y;
            if (grip == Grip.Move)
            {
                Location = new Point(dragBounds.X + dx, dragBounds.Y + dy);
                return;
            }

            // Proportions are locked: follow whichever axis was pulled furthest, and keep the
            // opposite side (or its centre line) fixed.
            double wx = (grip & Grip.Left) != 0 ? -dx : (grip & Grip.Right) != 0 ? dx : double.NaN;
            double hy = (grip & Grip.Top) != 0 ? -dy : (grip & Grip.Bottom) != 0 ? dy : double.NaN;
            double byHeight = hy * dragBounds.Width / dragBounds.Height;
            double grow = double.IsNaN(wx) ? byHeight : double.IsNaN(hy) ? wx
                : Math.Abs(wx) >= Math.Abs(byHeight) ? wx : byHeight;
            Size s = SizeForWidth((int)Math.Round(dragBounds.Width + grow));
            int x = (grip & Grip.Left) != 0 ? dragBounds.Right - s.Width
                : (grip & Grip.Right) != 0 ? dragBounds.X : dragBounds.X + (dragBounds.Width - s.Width) / 2;
            int y = (grip & Grip.Top) != 0 ? dragBounds.Bottom - s.Height
                : (grip & Grip.Bottom) != 0 ? dragBounds.Y : dragBounds.Y + (dragBounds.Height - s.Height) / 2;
            resizing = true;
            Present(new Rectangle(x, y, s.Width, s.Height));
        }

        void EndDrag()
        {
            if (grip == Grip.None) return;
            grip = Grip.None;
            if (resizing) { resizing = false; Present(Bounds); }
            if (Bounds == dragBounds) return;   // just a click
            Home = Location;
            host.SaveState();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) EndDrag();
            else if (e.Button == MouseButtons.Right && grip == Grip.None) ShowMenu(PointToScreen(e.Location));
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) EndDrag();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (grip == Grip.None) ResizeAboutCentre(Width * Math.Pow(1.08, e.Delta / 120.0));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)3; return; }   // MA_NOACTIVATE
            base.WndProc(ref m);
        }

        // ---------- right-click menu ----------

        void ShowMenu(Point at)
        {
            var menu = new ContextMenuStrip();
            Action<string, Action> add = delegate(string text, Action run) { menu.Items.Add(Item(text, false, run)); };

            add("Change GIF…", ChangeGif);
            add("Add another GIF…", delegate
            {
                string p = host.PickFile();
                if (p != null) host.AddGif(p, this);
            });
            menu.Items.Add(new ToolStripSeparator());

            var size = new ToolStripMenuItem("Size");
            size.DropDownItems.Add(Item("Larger", false, delegate { ResizeAboutCentre(Width * 1.25); }));
            size.DropDownItems.Add(Item("Smaller", false, delegate { ResizeAboutCentre(Width / 1.25); }));
            size.DropDownItems.Add(new ToolStripSeparator());
            foreach (int pct in new[] { 25, 50, 75, 100, 150, 200, 300, 400 })
            {
                int w = (int)Math.Round(NaturalSize.Width * pct / 100.0);
                size.DropDownItems.Add(Item(pct == 100 ? "100% (original)" : pct + "%", Width == w, delegate { ResizeAboutCentre(w); }));
            }
            menu.Items.Add(size);
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Item("Always on top", Layer == Layer.Front, delegate { host.SetLayer(this, Layer.Front, IntPtr.Zero); }));
            add("Bring forward", delegate { host.StepForward(this); });
            add("Send backward", delegate { host.StepBackward(this); });
            menu.Items.Add(Item("Behind everything", Layer == Layer.Back, delegate { host.SetLayer(this, Layer.Back, IntPtr.Zero); }));

            var above = new ToolStripMenuItem("Keep just in front of");
            foreach (KeyValuePair<IntPtr, string> w in host.AppWindows())
            {
                IntPtr h = w.Key;
                string title = w.Value.Length > 60 ? w.Value.Substring(0, 57) + "…" : w.Value;
                above.DropDownItems.Add(Item(title.Replace("&", "&&"), Layer == Layer.Above && AnchorWindow == h,
                    delegate { host.SetLayer(this, Layer.Above, h); }));
            }
            above.Enabled = above.DropDownItems.Count > 0;
            menu.Items.Add(above);
            menu.Items.Add(new ToolStripSeparator());

            bool auto = StartWithWindows.Enabled;
            menu.Items.Add(Item("Start with Windows", auto, delegate { host.SetStartWithWindows(!auto); }));
            add("Remove this GIF", delegate { host.Remove(this); });
            add("Quit", host.Quit);

            // The GIF itself never takes focus, so the hidden host does while the menu is open.
            // That is what lets a click elsewhere, or Esc, close the menu.
            IntPtr previous = Native.GetForegroundWindow();
            Native.SetForegroundWindow(host.Handle);
            menu.Closed += delegate
            {
                host.BeginInvoke((Action)delegate
                {
                    Action run = pending;
                    pending = null;
                    if (Native.GetForegroundWindow() == host.Handle && previous != host.Handle)
                        Native.SetForegroundWindow(previous);
                    menu.Dispose();
                    if (run != null) run();
                });
            };
            menu.Show(at);
        }
        Action pending;

        // Commands run after the menu has closed and focus is back where it was, so that
        // re-focusing the previous window can't undo a layer change.
        ToolStripMenuItem Item(string text, bool isChecked, Action run)
        {
            var item = new ToolStripMenuItem(text) { Checked = isChecked };
            item.Click += delegate { pending = run; };
            return item;
        }

        void ChangeGif()
        {
            string p = host.PickFile();
            if (p == null) return;
            Rectangle old = Bounds;
            try { LoadImage(p); }
            catch (Exception e)
            {
                if (!Host.IsBadImage(e)) throw;
                host.ShowLoadError(p);
                return;
            }
            // Keep it in the same place at about the same size.
            Size s = SizeForWidth(old.Width);
            Place(new Point(old.X, old.Y + (old.Height - s.Height) / 2), s.Width);
            ScheduleNext();
            host.SaveState();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                frameTimer.Dispose();
                settleTimer.Dispose();
                DropCache();
                if (scratch != null) { scratch.Dispose(); scratch = null; }
                if (image != null) { image.Dispose(); image = null; imageData.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>A 32-bit premultiplied bitmap that GDI+ can draw into and Windows can display.</summary>
    sealed class Dib : IDisposable
    {
        public readonly Size Size;
        public readonly IntPtr Bits, Dc;
        readonly IntPtr bitmap, old;

        public Dib(Size size)
        {
            Size = size;
            var bi = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER)),
                biWidth = size.Width,
                biHeight = -size.Height,   // top-down
                biPlanes = 1,
                biBitCount = 32
            };
            Dc = Native.CreateCompatibleDC(IntPtr.Zero);
            bitmap = Native.CreateDIBSection(Dc, ref bi, 0, out Bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
            {
                Native.DeleteDC(Dc);
                throw new OutOfMemoryException("Could not allocate a frame.");
            }
            old = Native.SelectObject(Dc, bitmap);
        }

        public void Dispose()
        {
            Native.SelectObject(Dc, old);
            Native.DeleteObject(bitmap);
            Native.DeleteDC(Dc);
        }
    }

    static class Native
    {
        public const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        public const int GWL_EXSTYLE = -20;
        public const uint GW_OWNER = 4;
        public const uint SWP_ZONLY = 0x1 | 0x2 | 0x10 | 0x200;   // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
        public const uint EVENT_SYSTEM_FOREGROUND = 3;
        public const int WM_MOUSEACTIVATE = 0x21, WM_COPYDATA = 0x4A, WM_DISPLAYCHANGE = 0x7E;
        public const int COPYDATA_ID = 0x474946;
        public static readonly IntPtr HWND_TOPMOST = (IntPtr)(-1), HWND_NOTOPMOST = (IntPtr)(-2), HWND_BOTTOM = (IntPtr)1;

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] public struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
        [StructLayout(LayoutKind.Sequential)] public struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
        delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pos, ref SIZE size, IntPtr src, ref POINT srcPos, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc p, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l, uint flags, uint ms, out IntPtr result);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);

        /// <summary>All top-level windows, front to back.</summary>
        public static List<IntPtr> ZOrder()
        {
            var list = new List<IntPtr>();
            EnumWindows(delegate(IntPtr h, IntPtr l) { list.Add(h); return true; }, IntPtr.Zero);
            return list;
        }

        public static bool IsTopmost(IntPtr h) { return (GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0; }

        /// <summary>In front of every normal window, but below "always on top" ones.</summary>
        public static void PlaceTopOfNormal(IntPtr h)
        {
            SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_ZONLY);
            SetWindowPos(h, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_ZONLY);
        }

        public static bool IsCloaked(IntPtr h)   // e.g. on another virtual desktop
        {
            int v;
            return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0;
        }

        static string ClassName(IntPtr h)
        {
            var s = new StringBuilder(64);
            GetClassName(h, s, s.Capacity);
            return s.ToString();
        }

        public static bool IsShellClass(IntPtr h)
        {
            string c = ClassName(h);
            return c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd";
        }

        public static bool IsDesktopWindow(IntPtr h)
        {
            string c = ClassName(h);
            return (c == "Progman" || c == "WorkerW") && FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero;
        }

        public static string WindowText(IntPtr h)
        {
            var s = new StringBuilder(GetWindowTextLength(h) + 1);
            GetWindowText(h, s, s.Capacity);
            return s.ToString();
        }

        public static string ProcessName(IntPtr h)
        {
            int pid;
            GetWindowThreadProcessId(h, out pid);
            try { using (Process p = Process.GetProcessById(pid)) return p.ProcessName; }
            catch (ArgumentException) { return ""; }
            catch (InvalidOperationException) { return ""; }
        }
    }
}
