using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Sticky Notes")]
[assembly: System.Reflection.AssemblyProduct("Sticky Notes")]
[assembly: System.Reflection.AssemblyVersion("1.3.1.0")]

namespace StickyNotes
{
    public class NoteData
    {
        public string Id { get; set; }
        public string Text { get; set; }
        public string Color { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        /// Names of the files attached to this note (kept in files\<Id>\).
        public List<string> Files { get; set; }
        /// True: this note stays above every window. False: it lives on the desktop.
        public bool Pinned { get; set; }
    }

    public class Palette
    {
        public string Name; public Color Body; public Color Header; public Color Text;
        public Palette(string name, string body, string header, string text)
        {
            Name = name; Body = ColorTranslator.FromHtml(body);
            Header = ColorTranslator.FromHtml(header); Text = ColorTranslator.FromHtml(text);
        }

        public static readonly Palette[] All = new Palette[] {
            new Palette("Yellow", "#FFF6C7", "#FCE98A", "#4A3F12"),
            new Palette("Green",  "#DDF4E4", "#B5E6C4", "#1F4A2C"),
            new Palette("Blue",   "#DCEBFD", "#B4D3FA", "#173A63"),
            new Palette("Pink",   "#FDE2EC", "#F9BFD3", "#5E1D35"),
            new Palette("Purple", "#ECE4FD", "#D3C3FA", "#3A2669"),
            new Palette("Orange", "#FEE8D6", "#FBCDA6", "#5E3412"),
            new Palette("Gray",   "#EEF0F4", "#D8DCE4", "#2B313C"),
        };

        public static Palette Get(string name)
        {
            foreach (var p in All) if (p.Name == name) return p;
            return All[0];
        }
    }

    public static class Ui
    {
        public static float Scale = 1f;
        public static int S(int v) { return (int)Math.Round(v * Scale); }
    }

    static class Native
    {
        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);

        /// True when the window is the desktop or other Windows shell UI (taskbar, the
        /// window Windows 11 puts in front for "Show desktop"), i.e. not an app window.
        public static bool IsShell(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || IsDesktop(hWnd)) return true;
            var sb = new System.Text.StringBuilder(64);
            GetClassName(GetAncestor(hWnd, 2), sb, 64);
            if (sb.ToString() == "CabinetWClass") return false; // a File Explorer window is an app
            try
            {
                uint pid; GetWindowThreadProcessId(hWnd, out pid);
                using (var p = Process.GetProcessById((int)pid))
                    return string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// True when the window is (part of) the Windows desktop.
        public static bool IsDesktop(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            var sb = new System.Text.StringBuilder(64);
            GetClassName(GetAncestor(hWnd, 2), sb, 64); // GA_ROOT
            string c = sb.ToString();
            return c == "Progman" || c == "WorkerW";
        }
    }

    public class Store
    {
        static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StickyNotes");
        static readonly string FilePath = Path.Combine(Dir, "notes.json");

        public static string FilesDir(string id) { return Path.Combine(Dir, "files", id); }
        public static string FilePathOf(string id, string name) { return Path.Combine(FilesDir(id), name); }

        /// Copies a file into the note's folder and returns the name it was stored under.
        public static string AddFile(string id, string source)
        {
            string dir = FilesDir(id);
            Directory.CreateDirectory(dir);
            string name = Path.GetFileName(source);
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; File.Exists(Path.Combine(dir, name)); i++) name = stem + " (" + i + ")" + ext;
            File.Copy(source, Path.Combine(dir, name));
            return name;
        }

        public static void RemoveFile(string id, string name)
        {
            try { File.Delete(FilePathOf(id, name)); } catch { }
        }

        public static void RemoveFiles(string id)
        {
            try { if (Directory.Exists(FilesDir(id))) Directory.Delete(FilesDir(id), true); } catch { }
        }

        public static string DataDir { get { return Dir; } }

        public static List<NoteData> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<NoteData>();
                var list = new JavaScriptSerializer().Deserialize<List<NoteData>>(File.ReadAllText(FilePath));
                return list ?? new List<NoteData>();
            }
            catch
            {
                // Keep a copy of an unreadable file instead of overwriting it.
                try { File.Copy(FilePath, FilePath + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss")); } catch { }
                return new List<NoteData>();
            }
        }

        public static void Save(List<NoteData> notes)
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(notes));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
    }

    public class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "StickyNotes";

        static string Command { get { return "\"" + Application.ExecutablePath + "\""; } }

        public static bool IsEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(Name) != null;
        }

        public static void SetPath(string exe)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(Name, "\"" + exe + "\"");
        }

        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Name, Command);
                else if (k.GetValue(Name) != null) k.DeleteValue(Name);
            }
        }
    }

    public class IconButton : Control
    {
        public string Glyph;
        bool hover;
        public IconButton(string glyph, string tip, ToolTip tt)
        {
            Glyph = glyph; Size = new Size(Ui.S(28), Ui.S(28)); Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            tt.SetToolTip(this, tip);
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            if (hover)
                using (var b = new SolidBrush(Color.FromArgb(28, 0, 0, 0)))
                using (var path = Rounded(new Rectangle(Ui.S(2), Ui.S(2), Width - Ui.S(4), Height - Ui.S(4)), Ui.S(6)))
                    g.FillPath(b, path);
            using (var f = new Font("Segoe MDL2 Assets", 9f))
            using (var b = new SolidBrush(ForeColor))
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.DrawString(Glyph, f, b, new RectangleF(0, 1, Width, Height), sf);
            }
        }
        public static GraphicsPath Rounded(Rectangle r, int rad)
        {
            var p = new GraphicsPath(); int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
    }

    public class NoteForm : Form
    {
        public NoteData Data;
        readonly App app;
        readonly Panel header;
        readonly TextBox box;
        readonly IconButton addBtn, colorBtn, delBtn, attachBtn, pinBtn;
        /// Desktop note lifted above the desktop while "Show desktop" is on.
        public bool Raised;
        /// Desktop note already sent behind the other windows.
        public bool Back;
        readonly FlowLayoutPanel filesPanel;
        readonly ToolTip tips;
        static readonly int Grip = Ui.S(8);
        static readonly int HeaderH = Ui.S(34);

        public NoteForm(App app, NoteData data)
        {
            this.app = app; Data = data;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = data.Pinned; // a pinned note stays above every other window
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(Ui.S(180), Ui.S(140));
            Bounds = new Rectangle(data.X, data.Y, data.W, data.H);
            Padding = new Padding(1);
            Text = "Sticky Note";
            var tt = new ToolTip();
            tips = tt;

            header = new Panel { Dock = DockStyle.Top, Height = HeaderH, Cursor = Cursors.SizeAll };
            header.MouseDown += DragWindow;

            addBtn = new IconButton("\uE710", "New note", tt);
            colorBtn = new IconButton("\uE790", "Color", tt);
            delBtn = new IconButton("\uE74D", "Delete note", tt);
            addBtn.Click += delegate { app.NewNote(this); };
            colorBtn.Click += delegate { ShowColors(); };
            delBtn.Click += delegate { app.DeleteNote(this); };
            attachBtn = new IconButton("\uE723", "Attach files", tt);
            attachBtn.Click += delegate { PickFiles(); };
            header.Controls.Add(attachBtn);
            pinBtn = new IconButton("", "", tt);
            pinBtn.Click += delegate { Data.Pinned = !Data.Pinned; ApplyPin(); app.SaveSoon(); };
            header.Controls.Add(pinBtn);
            ApplyPin();
            header.Controls.Add(addBtn); header.Controls.Add(colorBtn); header.Controls.Add(delBtn);
            header.Resize += delegate { LayoutButtons(); };

            box = new TextBox
            {
                Multiline = true, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 11f), ScrollBars = ScrollBars.None,
                AcceptsReturn = true, AcceptsTab = true, WordWrap = true,
                Text = (data.Text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n")
            };
            box.TextChanged += delegate { Data.Text = box.Text; UpdateDirection(); app.SaveSoon(); };

            var bodyWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Ui.S(14), Ui.S(8), Ui.S(12), Ui.S(12)) };
            bodyWrap.Controls.Add(box);

            // Attached files: a strip of chips under the text, hidden while empty.
            filesPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true, Visible = false,
                Padding = new Padding(Ui.S(12), Ui.S(2), Ui.S(10), Ui.S(8))
            };

            Controls.Add(bodyWrap);
            Controls.Add(filesPanel);
            Controls.Add(header);

            // Files can also be dropped anywhere on the note.
            foreach (Control c in new Control[] { this, box, bodyWrap, filesPanel, header })
            {
                c.AllowDrop = true;
                c.DragEnter += delegate(object s, DragEventArgs e)
                {
                    if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
                };
                c.DragDrop += delegate(object s, DragEventArgs e)
                {
                    var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (dropped != null) AddFiles(dropped);
                };
            }

            RebuildFiles();
            ApplyColor();
            UpdateDirection();
            LayoutButtons();

            Move += delegate { SyncBounds(); };
            Resize += delegate { SyncBounds(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in Alt+Tab
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; // DWMWCP_ROUND (Windows 11 rounded corners + shadow)
            try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        void LayoutButtons()
        {
            int bw = delBtn.Width, y = (HeaderH - bw) / 2;
            delBtn.Location = new Point(header.Width - bw - Ui.S(6), y);
            colorBtn.Location = new Point(delBtn.Left - bw, y);
            attachBtn.Location = new Point(colorBtn.Left - bw, y);
            addBtn.Location = new Point(Ui.S(6), y);
            pinBtn.Location = new Point(addBtn.Right, y);
        }

        void DragWindow(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
        }

        void SyncBounds()
        {
            if (WindowState != FormWindowState.Normal) return;
            Data.X = Left; Data.Y = Top; Data.W = Width; Data.H = Height;
            app.SaveSoon();
        }

        public void ApplyColor()
        {
            var p = Palette.Get(Data.Color);
            BackColor = p.Header;
            header.BackColor = p.Header;
            foreach (Control c in header.Controls) c.ForeColor = p.Text;
            box.Parent.BackColor = p.Body;
            box.BackColor = p.Body;
            box.ForeColor = p.Text;
            filesPanel.BackColor = p.Body;
            foreach (Control c in filesPanel.Controls) { c.BackColor = p.Header; c.ForeColor = p.Text; }
            Invalidate(true);
        }

        void ApplyPin()
        {
            pinBtn.Glyph = Data.Pinned ? "" : "";
            tips.SetToolTip(pinBtn, Data.Pinned ? "Always on top: on (click to keep it on the desktop only)"
                                                : "Always on top: off (click to keep it above all windows)");
            pinBtn.Invalidate();
            Raised = false; Back = false;
            TopMost = Data.Pinned;
        }

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); Back = false; }

        void PickFiles()
        {
            using (var d = new OpenFileDialog { Multiselect = true, Title = "Attach files" })
                if (d.ShowDialog(this) == DialogResult.OK) AddFiles(d.FileNames);
        }

        void AddFiles(string[] paths)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (!File.Exists(path)) continue; // folders are skipped
                    string name = Store.AddFile(Data.Id, path);
                    if (Data.Files == null) Data.Files = new List<string>();
                    Data.Files.Add(name);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not attach " + Path.GetFileName(path) + ":\n" + ex.Message,
                        "Sticky Notes", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            RebuildFiles();
            app.SaveSoon();
        }

        void OpenFile(string name)
        {
            try { Process.Start(Store.FilePathOf(Data.Id, name)); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not open " + name + ":\n" + ex.Message,
                    "Sticky Notes", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void RemoveFile(string name)
        {
            var r = MessageBox.Show(this, "Remove \"" + name + "\" from this note?", "Sticky Notes",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            Data.Files.Remove(name);
            Store.RemoveFile(Data.Id, name);
            RebuildFiles();
            app.SaveSoon();
        }

        // One chip per attached file: click opens it, right-click for more.
        void RebuildFiles()
        {
            filesPanel.SuspendLayout();
            foreach (var old in filesPanel.Controls.Cast<Control>().ToArray()) old.Dispose();
            filesPanel.Controls.Clear();
            var pal = Palette.Get(Data.Color);
            if (Data.Files != null)
                foreach (var f in Data.Files)
                {
                    string name = f;
                    var chip = new Label
                    {
                        Text = name, AutoSize = true, AutoEllipsis = true,
                        MaximumSize = new Size(Ui.S(200), 0), Font = new Font("Segoe UI", 9f),
                        Padding = new Padding(Ui.S(6), Ui.S(3), Ui.S(6), Ui.S(3)),
                        Margin = new Padding(0, Ui.S(4), Ui.S(6), 0), Cursor = Cursors.Hand,
                        BackColor = pal.Header, ForeColor = pal.Text
                    };
                    tips.SetToolTip(chip, name + "  (click to open)");
                    var menu = new ContextMenuStrip();
                    menu.Items.Add("Open", null, delegate { OpenFile(name); });
                    menu.Items.Add("Show in folder", null, delegate
                    {
                        try { Process.Start("explorer.exe", "/select,\"" + Store.FilePathOf(Data.Id, name) + "\""); } catch { }
                    });
                    menu.Items.Add("Remove", null, delegate { RemoveFile(name); });
                    chip.ContextMenuStrip = menu;
                    chip.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) OpenFile(name); };
                    filesPanel.Controls.Add(chip);
                }
            filesPanel.Visible = filesPanel.Controls.Count > 0;
            filesPanel.ResumeLayout();
        }

        void ShowColors()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = true, ShowCheckMargin = false, ImageScalingSize = new Size(Ui.S(16), Ui.S(16)) };
            foreach (var p in Palette.All)
            {
                var pal = p;
                int isz = Ui.S(16); var bmp = new Bitmap(isz, isz);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(pal.Header)) g.FillEllipse(b, 1, 1, isz - 2, isz - 2);
                    using (var pen = new Pen(Color.FromArgb(60, 0, 0, 0))) g.DrawEllipse(pen, 1, 1, isz - 3, isz - 3);
                }
                var item = new ToolStripMenuItem(pal.Name, bmp);
                if (pal.Name == Palette.Get(Data.Color).Name) item.Font = new Font(item.Font, FontStyle.Bold);
                item.Click += delegate { Data.Color = pal.Name; ApplyColor(); app.SaveSoon(); };
                menu.Items.Add(item);
            }
            menu.Show(colorBtn, new Point(0, colorBtn.Height));
        }

        static bool IsRtlChar(char c)
        {
            return (c >= (char)0x0590 && c <= (char)0x08FF) || (c >= (char)0xFB1D && c <= (char)0xFDFF) || (c >= (char)0xFE70 && c <= (char)0xFEFF);
        }

        // Arabic/Hebrew notes read right-to-left, decided by the first letter typed.
        void UpdateDirection()
        {
            RightToLeft dir = RightToLeft.No;
            foreach (char c in box.Text)
            {
                if (IsRtlChar(c)) { dir = RightToLeft.Yes; break; }
                if (char.IsLetter(c)) break;
            }
            if (box.RightToLeft != dir)
            {
                int sel = box.SelectionStart;
                box.RightToLeft = dir;
                box.SelectionStart = sel;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            box.SelectionStart = box.TextLength;
            box.SelectionLength = 0;
        }

        public void FocusText()
        {
            box.Focus();
            box.SelectionStart = box.TextLength;
        }

        public bool IsEmpty { get { return box.Text.Trim().Length == 0 && (Data.Files == null || Data.Files.Count == 0); } }

        // Resize from any edge of the borderless window.
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x84) return; // WM_NCHITTEST
            long lp = m.LParam.ToInt64();
            var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            bool l = pt.X < Grip, r = pt.X >= ClientSize.Width - Grip;
            bool t = pt.Y < Grip, b = pt.Y >= ClientSize.Height - Grip;
            if (t && l) m.Result = (IntPtr)13;
            else if (t && r) m.Result = (IntPtr)14;
            else if (b && l) m.Result = (IntPtr)16;
            else if (b && r) m.Result = (IntPtr)17;
            else if (l) m.Result = (IntPtr)10;
            else if (r) m.Result = (IntPtr)11;
            else if (t) m.Result = (IntPtr)12;
            else if (b) m.Result = (IntPtr)15;
        }

        // Child controls cover the edges, so pass edge hits from them to the window.
        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            HookEdges(e.Control);
        }

        void HookEdges(Control c)
        {
            c.MouseMove += EdgeCursor;
            c.MouseDown += EdgeDown;
            c.ControlAdded += delegate(object s, ControlEventArgs ce) { HookEdges(ce.Control); };
            foreach (Control child in c.Controls) HookEdges(child);
        }

        int EdgeAt(Control c, Point p)
        {
            var pt = PointToClient(c.PointToScreen(p));
            bool l = pt.X < Grip, r = pt.X >= ClientSize.Width - Grip;
            bool t = pt.Y < Ui.S(4), b = pt.Y >= ClientSize.Height - Grip;
            if (t && l) return 13; if (t && r) return 14; if (b && l) return 16; if (b && r) return 17;
            if (l) return 10; if (r) return 11; if (t) return 12; if (b) return 15;
            return 0;
        }

        Cursor defaultCursorOf(Control c)
        {
            if (c is TextBox) return Cursors.IBeam;
            if (c is IconButton || c is Label) return Cursors.Hand;
            if (c == header) return Cursors.SizeAll;
            return Cursors.Default;
        }

        void EdgeCursor(object sender, MouseEventArgs e)
        {
            var c = (Control)sender;
            switch (EdgeAt(c, e.Location))
            {
                case 13: case 17: c.Cursor = Cursors.SizeNWSE; break;
                case 14: case 16: c.Cursor = Cursors.SizeNESW; break;
                case 10: case 11: c.Cursor = Cursors.SizeWE; break;
                case 12: case 15: c.Cursor = Cursors.SizeNS; break;
                default: c.Cursor = defaultCursorOf(c); break;
            }
        }

        void EdgeDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            int hit = EdgeAt((Control)sender, e.Location);
            if (hit == 0) return;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, 0xA1, (IntPtr)hit, IntPtr.Zero);
        }
    }

    public class App : ApplicationContext
    {
        readonly List<NoteData> notes;
        readonly List<NoteForm> forms = new List<NoteForm>();
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer saveTimer;
        readonly Control invoker;
        ToolStripMenuItem startupItem;

        public App()
        {
            invoker = new Control(); invoker.CreateControl();
            saveTimer = new System.Windows.Forms.Timer { Interval = 600 };
            saveTimer.Tick += delegate { saveTimer.Stop(); SaveNow(); };

            // Notes live on the desktop (behind app windows) unless pinned on top. Either
            // way "Show desktop" (Win+D) must not hide them: see KeepOnTop.
            var topTimer = new System.Windows.Forms.Timer { Interval = 400 };
            topTimer.Tick += delegate { KeepOnTop(); };
            topTimer.Start();

            notes = Store.Load();
            bool firstRun = notes.Count == 0 && !SettingsExist();
            if (firstRun) Startup.Set(true);
            else if (Startup.IsEnabled()) Startup.Set(true); // refresh path if the exe was moved

            tray = new NotifyIcon { Icon = AppIcon.Make(), Text = "Sticky Notes", Visible = true };
            tray.ContextMenuStrip = BuildMenu();
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowAll(); };

            foreach (var n in notes) Open(n, false);
            if (notes.Count == 0) NewNote(null);

            // Windows 11 hides new tray icons under the "^" arrow; show ours on the taskbar
            // once Explorer has registered it (only if the user never chose otherwise).
            var pinTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            pinTimer.Tick += delegate { pinTimer.Stop(); PromoteTrayIcon(); };
            pinTimer.Start();
        }

        static void PromoteTrayIcon()
        {
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    if (root == null) return;
                    foreach (var name in root.GetSubKeyNames())
                        using (var k = root.OpenSubKey(name, true))
                        {
                            if (k == null) continue;
                            var path = k.GetValue("ExecutablePath") as string;
                            if (path == null || !string.Equals(path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)) continue;
                            if (k.GetValue("IsPromoted") == null) k.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                        }
                }
            }
            catch { }
        }

        static bool SettingsExist()
        {
            return Directory.Exists(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StickyNotes"));
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("New note", null, delegate { NewNote(null); });
            m.Items.Add("Show all notes", null, delegate { ShowAll(); });
            m.Items.Add(new ToolStripSeparator());
            startupItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = Startup.IsEnabled() };
            startupItem.Click += delegate { Startup.Set(startupItem.Checked); };
            m.Items.Add(startupItem);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Exit", null, delegate { SaveNow(); tray.Visible = false; ExitThread(); });
            m.Opening += delegate { startupItem.Checked = Startup.IsEnabled(); };
            return m;
        }

        public void RunOnUi(Action a) { invoker.BeginInvoke(a); }

        void KeepOnTop()
        {
            IntPtr fg = Native.GetForegroundWindow();
            // Not while one of our own windows, menus or dialogs is in front.
            uint pid; Native.GetWindowThreadProcessId(fg, out pid);
            if (pid == (uint)Process.GetCurrentProcess().Id) return;
            bool desktopInFront = Native.IsShell(fg);
            const uint Quiet = 0x0001 | 0x0002 | 0x0010; // no size, no move, no focus
            foreach (var f in forms)
            {
                if (f.IsDisposed) continue;
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                if (!f.Visible) f.Show();
                if (f.Data.Pinned)
                {
                    Native.SetWindowPos(f.Handle, (IntPtr)(-1), 0, 0, 0, 0, Quiet); // HWND_TOPMOST
                }
                else if (desktopInFront)
                {
                    // "Show desktop" lifts the desktop over every window: lift the note
                    // back over it. A note covered by an app window is left where it is.
                    if (f.Raised) continue;
                    var mid = new Point(f.Left + f.Width / 2, f.Top + f.Height / 2);
                    if (!Native.IsDesktop(Native.WindowFromPoint(mid))) continue;
                    Native.SetWindowPos(f.Handle, (IntPtr)(-1), 0, 0, 0, 0, Quiet);
                    f.Raised = true; f.Back = false;
                }
                else if (f.Raised || !f.Back)
                {
                    // An app is in front: the note goes back to the desktop, behind it.
                    Native.SetWindowPos(f.Handle, (IntPtr)(-2), 0, 0, 0, 0, Quiet); // HWND_NOTOPMOST
                    Native.SetWindowPos(f.Handle, (IntPtr)1, 0, 0, 0, 0, Quiet);    // HWND_BOTTOM
                    f.Raised = false; f.Back = true;
                }
            }
        }

        /// Save and close (asked for by the installer / uninstaller).
        public void Quit() { saveTimer.Stop(); SaveNow(); tray.Visible = false; ExitThread(); }

        void Open(NoteData n, bool focus)
        {
            // Bring notes back if their monitor is gone.
            var rect = new Rectangle(n.X, n.Y, Math.Max(n.W, Ui.S(180)), Math.Max(n.H, Ui.S(140)));
            bool visible = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(rect.X, rect.Y, rect.Width, Ui.S(30))));
            if (!visible)
            {
                var wa = Screen.PrimaryScreen.WorkingArea;
                rect.Location = new Point(wa.Right - rect.Width - Ui.S(40), wa.Top + Ui.S(40));
            }
            n.X = rect.X; n.Y = rect.Y; n.W = rect.Width; n.H = rect.Height;

            var f = new NoteForm(this, n);
            forms.Add(f);
            f.Show();
            if (focus) { f.Activate(); f.FocusText(); }
        }

        public void NewNote(NoteForm from)
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int x, y;
            if (from != null) { x = from.Left + Ui.S(30); y = from.Top + Ui.S(30); }
            else { x = wa.Right - Ui.S(340) - (forms.Count % 6) * Ui.S(24); y = wa.Top + Ui.S(40) + (forms.Count % 6) * Ui.S(24); }
            var color = from != null ? Palette.All[(Array.IndexOf(Palette.All, Palette.Get(from.Data.Color)) + 1) % Palette.All.Length].Name
                                     : Palette.All[forms.Count % Palette.All.Length].Name;
            var n = new NoteData { Id = Guid.NewGuid().ToString("N"), Text = "", Color = color, X = x, Y = y, W = Ui.S(300), H = Ui.S(280) };
            notes.Add(n);
            Open(n, true);
            SaveSoon();
        }

        public void DeleteNote(NoteForm f)
        {
            if (!f.IsEmpty)
            {
                var r = MessageBox.Show(f, "Delete this note?", "Sticky Notes", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            notes.Remove(f.Data);
            Store.RemoveFiles(f.Data.Id);
            forms.Remove(f);
            f.Close();
            SaveNow();
        }

        public void ShowAll()
        {
            if (forms.Count == 0) { NewNote(null); return; }
            foreach (var f in forms)
            {
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                f.Show(); f.Activate();
            }
        }

        public void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }

        void SaveNow()
        {
            try { Store.Save(notes); } catch (Exception ex) { tray.ShowBalloonTip(3000, "Sticky Notes", "Could not save notes: " + ex.Message, ToolTipIcon.Error); }
        }
    }

    public static class AppIcon
    {
        public static Icon Make()
        {
            var bmp = Draw(SystemInformation.SmallIconSize.Width);
            return Icon.FromHandle(bmp.GetHicon());
        }

        public static Bitmap Draw(int size)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float s = size / 32f;
                var body = new Rectangle((int)(3 * s), (int)(3 * s), (int)(26 * s), (int)(26 * s));
                using (var path = IconButton.Rounded(body, Math.Max(2, (int)(5 * s))))
                {
                    using (var b = new SolidBrush(ColorTranslator.FromHtml("#FCE98A"))) g.FillPath(b, path);
                    using (var pen = new Pen(ColorTranslator.FromHtml("#C9A915"), Math.Max(1f, 1.2f * s))) g.DrawPath(pen, path);
                }
                using (var b = new SolidBrush(ColorTranslator.FromHtml("#F2D24B")))
                    g.FillRectangle(b, body.X + 1, body.Y + 1, body.Width - 1, (int)(6 * s));
                using (var pen = new Pen(ColorTranslator.FromHtml("#8A7316"), Math.Max(1f, 1.6f * s)))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 8 * s, 15 * s, 24 * s, 15 * s);
                    g.DrawLine(pen, 8 * s, 20 * s, 24 * s, 20 * s);
                    g.DrawLine(pen, 8 * s, 25 * s, 18 * s, 25 * s);
                }
            }
            return bmp;
        }
    }

    /// Per-user install: the exe lives in %LOCALAPPDATA%\Programs\StickyNotes, with a
    /// Start Menu shortcut, an "Installed apps" entry and the start-with-Windows entry.
    /// Running the exe from anywhere else installs (or updates) it, then starts it.
    static class Installer
    {
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\StickyNotes";
        public const string QuitEvent = "StickyNotes.Quit.v1";

        static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "StickyNotes"); }
        }
        static string Exe { get { return Path.Combine(Dir, "StickyNotes.exe"); } }
        static string Shortcut
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Sticky Notes.lnk"); }
        }

        public static bool IsInstalledCopy
        {
            get { return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase); }
        }

        /// Asks the running app to save and close, then waits for it to go.
        static void StopRunning()
        {
            int me = Process.GetCurrentProcess().Id;
            Func<Process[]> others = () => Process.GetProcessesByName("StickyNotes").Where(p => p.Id != me).ToArray();
            if (others().Length == 0) return;
            try
            {
                EventWaitHandle quit;
                if (EventWaitHandle.TryOpenExisting(QuitEvent, out quit)) { quit.Set(); quit.Dispose(); }
            }
            catch { }
            for (int i = 0; i < 30 && others().Length > 0; i++) Thread.Sleep(100);
            // A version older than 1.1 does not know the quit signal.
            foreach (var p in others()) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
        }

        static bool SameFile(string a, string b)
        {
            try
            {
                if (!File.Exists(a) || !File.Exists(b)) return false;
                byte[] x = File.ReadAllBytes(a), y = File.ReadAllBytes(b);
                return x.Length == y.Length && x.SequenceEqual(y);
            }
            catch { return false; }
        }

        static void MakeShortcut(string lnk, string target)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            var flags = System.Reflection.BindingFlags.InvokeMethod;
            var set = System.Reflection.BindingFlags.SetProperty;
            object sc = t.InvokeMember("CreateShortcut", flags, null, shell, new object[] { lnk });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", set, null, sc, new object[] { target });
            st.InvokeMember("WorkingDirectory", set, null, sc, new object[] { Path.GetDirectoryName(target) });
            st.InvokeMember("Description", set, null, sc, new object[] { "Sticky Notes" });
            st.InvokeMember("Save", flags, null, sc, null);
        }

        /// Copies this exe into place and registers it. Returns false when it could not.
        public static bool Install()
        {
            try
            {
                bool fresh = !File.Exists(Exe);
                bool autoStart = fresh || Startup.IsEnabled();
                if (!SameFile(Application.ExecutablePath, Exe))
                {
                    StopRunning();
                    Directory.CreateDirectory(Dir);
                    for (int i = 0; ; i++)
                    {
                        try { File.Copy(Application.ExecutablePath, Exe, true); break; }
                        catch (IOException) { if (i >= 20) throw; Thread.Sleep(150); }
                    }
                }
                MakeShortcut(Shortcut, Exe);
                using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    k.SetValue("DisplayName", "Sticky Notes");
                    k.SetValue("DisplayVersion", Application.ProductVersion);
                    k.SetValue("Publisher", "Sticky Notes");
                    k.SetValue("DisplayIcon", Exe);
                    k.SetValue("InstallLocation", Dir);
                    k.SetValue("UninstallString", "\"" + Exe + "\" /uninstall");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
                }
                if (autoStart) Startup.SetPath(Exe);
                Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Dir });
                if (fresh)
                    MessageBox.Show("Sticky Notes is installed.\n\nIt is in the Start menu and opens when Windows starts.",
                        "Sticky Notes", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Sticky Notes could not be installed, so it runs from this folder instead.\n\n" + ex.Message,
                    "Sticky Notes", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        public static void Uninstall(bool quiet)
        {
            if (!quiet)
            {
                var r = MessageBox.Show("Uninstall Sticky Notes?", "Sticky Notes", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            bool wipe = !quiet && MessageBox.Show("Also delete your notes and their attached files?", "Sticky Notes",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            StopRunning();
            Startup.Set(false);
            try { File.Delete(Shortcut); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            if (wipe) { try { Directory.Delete(Store.DataDir, true); } catch { } }
            // The exe cannot delete itself: a hidden command removes the folder once we exit.
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + Dir + "\"")
                {
                    WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath()
                });
            }
            catch { }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            if (args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                Installer.Uninstall(args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase)));
                return;
            }
            // Started from a download / desktop folder: install it and run the installed copy.
            if (!Installer.IsInstalledCopy && !args.Any(a => a.Equals("/portable", StringComparison.OrdinalIgnoreCase)))
            {
                if (Installer.Install()) return;
            }

            bool created;
            using (var mutex = new Mutex(true, "StickyNotes.SingleInstance.v1", out created))
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "StickyNotes.NewNote.v1"))
            using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEvent))
            {
                if (!created) { signal.Set(); return; } // already running: ask it for a new note

                try { Native.SetProcessDPIAware(); } catch { }
                using (var g = Graphics.FromHwnd(IntPtr.Zero)) Ui.Scale = g.DpiX / 96f;
                Application.SetCompatibleTextRenderingDefault(false);
                var app = new App();

                var listener = new Thread(() =>
                {
                    while (true)
                    {
                        int which = WaitHandle.WaitAny(new WaitHandle[] { signal, quit });
                        if (which == 1) { app.RunOnUi(() => app.Quit()); return; }
                        app.RunOnUi(() => app.NewNote(null));
                    }
                }) { IsBackground = true };
                listener.Start();

                Application.Run(app);
            }
        }
    }
}
