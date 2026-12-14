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
[assembly: System.Reflection.AssemblyVersion("1.4.0.0")]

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
        /// "done", "canceled", or null while the note is open. Closed notes live in the history.
        public string Status { get; set; }
        /// When the note was marked done or canceled ("yyyy-MM-dd HH:mm").
        public string ClosedAt { get; set; }
    }

    /// A group window: notes dropped on it are stacked inside it, in this order.
    public class GroupData
    {
        public string Id { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        /// Ids of the notes in the group, top to bottom.
        public List<string> Notes { get; set; }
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
        static readonly string GroupsPath = Path.Combine(Dir, "groups.json");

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

        public static List<GroupData> LoadGroups()
        {
            try
            {
                if (!File.Exists(GroupsPath)) return new List<GroupData>();
                var list = new JavaScriptSerializer().Deserialize<List<GroupData>>(File.ReadAllText(GroupsPath));
                return list ?? new List<GroupData>();
            }
            catch
            {
                try { File.Copy(GroupsPath, GroupsPath + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss")); } catch { }
                return new List<GroupData>();
            }
        }

        public static void Save(List<NoteData> notes, List<GroupData> groups)
        {
            Directory.CreateDirectory(Dir);
            Write(FilePath, new JavaScriptSerializer().Serialize(notes));
            Write(GroupsPath, new JavaScriptSerializer().Serialize(groups));
        }

        static void Write(string path, string json)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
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

    /// A borderless window that lives on the desktop (see App.KeepOnTop): a note or a group.
    public class Floating : Form
    {
        /// Lifted above the desktop while "Show desktop" is on.
        public bool Raised;
        /// Already sent behind the other windows.
        public bool Back;
        public virtual bool AlwaysOnTop { get { return false; } }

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

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); Back = false; }
    }

    public class NoteForm : Floating
    {
        public NoteData Data;
        readonly App app;
        readonly Panel header;
        readonly TextBox box;
        readonly IconButton addBtn, colorBtn, delBtn, attachBtn, pinBtn, groupBtn, doneBtn, cancelBtn;
        /// The group this note sits in, or null when it is a window of its own.
        public GroupForm Group;
        bool pressed, dragging;
        Point downAt;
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
            header.MouseDown += HeaderDown;
            header.MouseMove += HeaderMove;
            header.MouseUp += delegate { pressed = false; };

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
            groupBtn = new IconButton("", "Put this note in a new group", tt);
            groupBtn.Click += delegate { app.GroupFromNote(this, null); };
            header.Controls.Add(groupBtn);
            doneBtn = new IconButton("", "Done: move this note to the history", tt);
            cancelBtn = new IconButton("", "Cancel: move this note to the history", tt);
            doneBtn.Click += delegate { app.CloseNote(this, "done"); };
            cancelBtn.Click += delegate { app.CloseNote(this, "canceled"); };
            header.Controls.Add(doneBtn); header.Controls.Add(cancelBtn);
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
            // In a group the wheel scrolls the group, not the (scrollbar-less) text box.
            box.MouseWheel += delegate(object s, MouseEventArgs e)
            {
                if (Group == null) return;
                var h = e as HandledMouseEventArgs;
                if (h != null) h.Handled = true;
                Group.ScrollBy(e.Delta);
            };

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
            Resize += delegate { SyncBounds(); if (Group != null) ApplyShape(); };
        }

        public override bool AlwaysOnTop { get { return Data.Pinned; } }

        void LayoutButtons()
        {
            int bw = delBtn.Width, y = (HeaderH - bw) / 2;
            delBtn.Location = new Point(header.Width - bw - Ui.S(6), y);
            colorBtn.Location = new Point(delBtn.Left - bw, y);
            attachBtn.Location = new Point(colorBtn.Left - bw, y);
            cancelBtn.Location = new Point(attachBtn.Left - bw, y);
            doneBtn.Location = new Point(cancelBtn.Left - bw, y);
            addBtn.Location = new Point(Ui.S(6), y);
            pinBtn.Location = new Point(addBtn.Right, y);
            groupBtn.Location = new Point(pinBtn.Right, y);
        }

        void HeaderDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (Group == null) { MoveLoop(false); return; }
            // In a group: the note leaves it once the mouse really moves.
            pressed = true; downAt = Cursor.Position;
        }

        void HeaderMove(object sender, MouseEventArgs e)
        {
            if (!pressed || Group == null) return;
            if ((e.Button & MouseButtons.Left) == 0) { pressed = false; return; }
            Point p = Cursor.Position; Size ds = SystemInformation.DragSize;
            if (Math.Abs(p.X - downAt.X) < ds.Width && Math.Abs(p.Y - downAt.Y) < ds.Height) return;
            pressed = false;
            Point loc = PointToScreen(Point.Empty);
            // Keep the grabbed point under the mouse once the note gets its own width back.
            int grab = Math.Min(p.X - loc.X, Math.Max(Ui.S(20), Data.W - Ui.S(100)));
            app.TakeOut(this, new Point(p.X - grab, loc.Y));
            MoveLoop(true);
        }

        /// Moves the window with the mouse until the button is released, then lets the
        /// app put it in the group it was dropped on.
        void MoveLoop(bool left)
        {
            Point start = Location;
            dragging = true;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
            dragging = false;
            app.Dropped(this, left || Location != start);
        }

        void SyncBounds()
        {
            if (Group != null)
            {
                // Inside a group only the height is the note's own; X/Y/W keep its desktop place.
                if (Height != Data.H) { Data.H = Height; app.SaveSoon(); }
                return;
            }
            if (WindowState != FormWindowState.Normal || !TopLevel) return;
            Data.X = Left; Data.Y = Top; Data.W = Width; Data.H = Height;
            if (dragging) app.DragHover(this);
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

        /// Shows a blue frame while another note is dragged over this one (drop = make a group).
        public void SetDropHighlight(bool on)
        {
            if (dropLit == on) return;
            dropLit = on;
            Padding = new Padding(on ? Ui.S(3) : 1);
            BackColor = on ? ColorTranslator.FromHtml("#1D6FD9") : Palette.Get(Data.Color).Header;
        }
        bool dropLit;

        /// Inside a group a note gets rounded corners (Windows only rounds top-level windows).
        void ApplyShape()
        {
            var old = Region;
            if (Group != null && Width > 0 && Height > 0)
                using (var p = IconButton.Rounded(new Rectangle(0, 0, Width, Height), Ui.S(8))) Region = new Region(p);
            else if (old != null) Region = null;
            if (old != null) old.Dispose();
        }

        public void ApplyPin()
        {
            ApplyShape();
            pinBtn.Visible = Group == null; // a grouped note follows its group
            groupBtn.Visible = Group == null;
            pinBtn.Glyph = Data.Pinned ? "" : "";
            tips.SetToolTip(pinBtn, Data.Pinned ? "Always on top: on (click to keep it on the desktop only)"
                                                : "Always on top: off (click to keep it above all windows)");
            pinBtn.Invalidate();
            Raised = false; Back = false;
            TopMost = Data.Pinned && Group == null;
        }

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

        /// The same rule as the note's own text box: the first letter decides the direction.
        public static bool IsRtlText(string t)
        {
            foreach (char c in t ?? "")
            {
                if (IsRtlChar(c)) return true;
                if (char.IsLetter(c)) return false;
            }
            return false;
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
            if (Group != null) { if (b) m.Result = (IntPtr)15; return; } // in a group: height only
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
            if (Group != null) return b ? 15 : 0;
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

    /// The scrolling list inside a group. It must not jump to a note that gets focus.
    public class GroupFlow : FlowLayoutPanel
    {
        protected override Point ScrollToControl(Control activeControl) { return DisplayRectangle.Location; }
        // The empty space between notes belongs to the glass behind (GroupChrome).
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST: HTTRANSPARENT
            base.WndProc(ref m);
        }
    }

    /// A panel the mouse goes through (to the window behind it in this app).
    public class PassPanel : Panel
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // HTTRANSPARENT
            base.WndProc(ref m);
        }
    }

    /// Draws a 32-bit picture with per-pixel transparency as a window (smooth edges and shadow).
    static class Layered
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct Blend { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref Point pos, ref Size size, IntPtr src,
            ref Point srcPos, int key, ref Blend blend, int flags);

        public static void Show(IntPtr hwnd, Bitmap bmp, Point pos)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
            try
            {
                var size = bmp.Size; var src = Point.Empty;
                var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 }; // AC_SRC_ALPHA
                UpdateLayeredWindow(hwnd, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2); // ULW_ALPHA
            }
            finally
            {
                SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    /// The look of a group: a rounded see-through glass panel with a soft shadow, the
    /// title, the delete button and a slim scrollbar. It is a window kept right behind
    /// the group window, which is see-through everywhere except its notes, so clicks on
    /// the glass land here.
    public class GroupChrome : Form
    {
        public const double FillOpacity = 0.5;
        readonly GroupForm group;
        static readonly int M = Ui.S(14);        // room around the panel for the shadow (also the resize edge)
        static readonly int Radius = Ui.S(12);
        static readonly int Edge = Ui.S(3);      // resize edge reaches this far into the panel (clear of the scrollbar)
        bool hoverDel, pressDel, hoverHist, pressHist, hoverThumb, dragThumb;
        int dragOffset;

        public GroupChrome(GroupForm group)
        {
            this.group = group;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Sticky Notes group";
        }

        public static Rectangle Around(Rectangle groupBounds) { var r = groupBounds; r.Inflate(M, M); return r; }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x80000 | 0x08000000; // TOOLWINDOW | LAYERED | NOACTIVATE
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; } // WM_MOUSEACTIVATE: MA_NOACTIVATE
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        // ---- geometry (in this window's coordinates) ----
        Rectangle Panel { get { return new Rectangle(M, M, Width - 2 * M, Height - 2 * M); } }
        Rectangle DelRect
        {
            get { var p = Panel; int s = Ui.S(30); return new Rectangle(p.Right - Ui.S(8) - s, p.Y + (GroupForm.HeaderH - s) / 2, s, s); }
        }
        /// The history button, just left of the delete button.
        Rectangle HistRect
        {
            get { var d = DelRect; return new Rectangle(d.X - d.Width - Ui.S(2), d.Y, d.Width, d.Height); }
        }
        Rectangle Track
        {
            get { var p = Panel; return new Rectangle(p.Right - GroupForm.RightGap, p.Y + GroupForm.HeaderH, GroupForm.RightGap, p.Height - GroupForm.HeaderH - GroupForm.BottomGap); }
        }

        bool Thumb(out Rectangle thumb, out int max, out int travel)
        {
            thumb = Rectangle.Empty; max = 0; travel = 0;
            int pos, view, content;
            if (!group.ScrollInfo(out pos, out max, out view, out content)) return false;
            var t = Track; t.Inflate(0, -Ui.S(2));
            int h = Math.Max(Ui.S(32), t.Height * view / Math.Max(1, content));
            travel = Math.Max(1, t.Height - h);
            int w = (hoverThumb || dragThumb) ? Ui.S(6) : Ui.S(4);
            int y = t.Y + (int)((long)travel * pos / Math.Max(1, max));
            thumb = new Rectangle(t.X + (t.Width - w) / 2, y, w, h);
            return true;
        }

        /// Resize hit code for a point, or 0.
        int EdgeAt(Point pt)
        {
            var p = Panel;
            bool l = pt.X < p.X + Edge, r = pt.X >= p.Right - Edge;
            bool t = pt.Y < p.Y + Edge, b = pt.Y >= p.Bottom - Edge;
            if (t && l) return 13; if (t && r) return 14; if (b && l) return 16; if (b && r) return 17;
            if (l) return 10; if (r) return 11; if (t) return 12; if (b) return 15;
            return 0;
        }

        // ---- drawing ----
        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        public void Redraw()
        {
            if (!IsHandleCreated || !Visible || Width <= 2 * M || Height <= 2 * M) return;
            var ink = ColorTranslator.FromHtml("#2B313C");
            var accent = ColorTranslator.FromHtml("#1D6FD9");
            using (var bmp = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    var p = Panel;
                    var pf = new RectangleF(p.X, p.Y, p.Width - 1, p.Height - 1);
                    using (var panel = RoundRect(pf, Radius))
                    {
                        // Soft shadow outside the panel only, so the glass is not darkened.
                        using (var outside = new Region(new Rectangle(0, 0, Width, Height)))
                        {
                            outside.Exclude(panel);
                            g.Clip = outside;
                            for (int i = M; i >= 1; i--)
                            {
                                var r = pf; r.Inflate(i, i); r.Offset(0, Ui.S(2));
                                int a = (int)(26 * Math.Pow(1 - (i - 1) / (double)M, 2.2));
                                using (var sp = RoundRect(r, Radius + i))
                                using (var pen = new Pen(Color.FromArgb(a, 0, 0, 0), 1.5f))
                                    g.DrawPath(pen, sp);
                            }
                            g.ResetClip();
                        }

                        var fill = group.Highlight ? Color.FromArgb(200, 0xDC, 0xEB, 0xFD)
                                                   : Color.FromArgb((int)(255 * FillOpacity), 0xF2, 0xF4, 0xF9);
                        using (var b = new SolidBrush(fill)) g.FillPath(b, panel);
                        // A light inner rim and a thin outer line, like Windows 11 surfaces.
                        var inner = pf; inner.Inflate(-1, -1);
                        using (var ip = RoundRect(inner, Radius - 1))
                        using (var pen = new Pen(Color.FromArgb(110, 255, 255, 255), 1f)) g.DrawPath(pen, ip);
                        using (var pen = group.Highlight ? new Pen(Color.FromArgb(230, accent), Ui.S(2))
                                                         : new Pen(Color.FromArgb(46, 0, 0, 0), 1f))
                            g.DrawPath(pen, panel);
                    }

                    // Title: "Group" and the note count.
                    int count = group.Notes.Count();
                    using (var tf = new Font("Segoe UI Semibold", 10f))
                    using (var cf = new Font("Segoe UI", 9f))
                    using (var tb = new SolidBrush(ink))
                    using (var cb = new SolidBrush(Color.FromArgb(150, ink)))
                    {
                        var sf = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
                        var head = new RectangleF(p.X + Ui.S(16), p.Y, p.Width, GroupForm.HeaderH);
                        g.DrawString("Group", tf, tb, head, sf);
                        float w = g.MeasureString("Group", tf, PointF.Empty, sf).Width;
                        head.X += w + Ui.S(8);
                        g.DrawString(count == 1 ? "1 note" : count + " notes", cf, cb, head, sf);
                    }

                    // Delete button.
                    var dr = DelRect;
                    if (hoverDel)
                        using (var hp = RoundRect(dr, Ui.S(6)))
                        using (var b = new SolidBrush(Color.FromArgb(pressDel ? 34 : 20, 0, 0, 0))) g.FillPath(b, hp);
                    using (var f = new Font("Segoe MDL2 Assets", 9.5f))
                    using (var b = new SolidBrush(Color.FromArgb(hoverDel ? 230 : 170, ink)))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString("\uE74D", f, b, new RectangleF(dr.X, dr.Y + 1, dr.Width, dr.Height), sf);
                    }

                    // History button.
                    var hr = HistRect;
                    if (hoverHist)
                        using (var hp = RoundRect(hr, Ui.S(6)))
                        using (var b = new SolidBrush(Color.FromArgb(pressHist ? 34 : 20, 0, 0, 0))) g.FillPath(b, hp);
                    using (var f = new Font("Segoe MDL2 Assets", 9.5f))
                    using (var b = new SolidBrush(Color.FromArgb(hoverHist ? 230 : 170, ink)))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString("\uE81C", f, b, new RectangleF(hr.X, hr.Y + 1, hr.Width, hr.Height), sf);
                    }

                    if (count == 0)
                    {
                        // Empty: a dashed drop area with a hint.
                        var area = new RectangleF(p.X + Ui.S(12), p.Y + GroupForm.HeaderH, p.Width - Ui.S(24), p.Height - GroupForm.HeaderH - Ui.S(12));
                        using (var ap = RoundRect(area, Ui.S(8)))
                        using (var pen = new Pen(Color.FromArgb(group.Highlight ? 200 : 90, group.Highlight ? accent : ink), 1.2f) { DashStyle = DashStyle.Dash })
                            g.DrawPath(pen, ap);
                        using (var f = new Font("Segoe UI", 10f))
                        using (var b = new SolidBrush(Color.FromArgb(170, ink)))
                        {
                            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                            g.DrawString("Drag notes here", f, b, area, sf);
                        }
                    }

                    Rectangle th; int max, travel;
                    if (Thumb(out th, out max, out travel))
                        using (var tp = RoundRect(th, th.Width / 2f))
                        using (var b = new SolidBrush(Color.FromArgb((hoverThumb || dragThumb) ? 150 : 95, 0, 0, 0))) g.FillPath(b, tp);
                }
                Layered.Show(Handle, bmp, Location);
            }
        }

        // ---- mouse ----
        void SetHover(bool del, bool hist, bool thumb)
        {
            if (del == hoverDel && hist == hoverHist && thumb == hoverThumb) return;
            hoverDel = del; hoverHist = hist; hoverThumb = thumb; Redraw();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Rectangle th; int max, travel;
            bool hasThumb = Thumb(out th, out max, out travel);
            if (dragThumb)
            {
                group.ScrollTo((int)((long)(e.Y - dragOffset - Track.Y - Ui.S(2)) * max / travel));
                return;
            }
            int edge = EdgeAt(e.Location);
            bool del = edge == 0 && DelRect.Contains(e.Location);
            bool hist = edge == 0 && HistRect.Contains(e.Location);
            bool onTrack = edge == 0 && hasThumb && Track.Contains(e.Location);
            SetHover(del, hist, onTrack);
            switch (edge)
            {
                case 13: case 17: Cursor = Cursors.SizeNWSE; break;
                case 14: case 16: Cursor = Cursors.SizeNESW; break;
                case 10: case 11: Cursor = Cursors.SizeWE; break;
                case 12: case 15: Cursor = Cursors.SizeNS; break;
                default:
                    Cursor = del || hist || onTrack ? Cursors.Default
                           : e.Y < Panel.Y + GroupForm.HeaderH ? Cursors.SizeAll : Cursors.Default;
                    break;
            }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (!dragThumb) SetHover(false, false, false); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int edge = EdgeAt(e.Location);
            if (edge != 0) { MoveOrSize(edge); return; }
            if (DelRect.Contains(e.Location)) { pressDel = true; Redraw(); return; }
            if (HistRect.Contains(e.Location)) { pressHist = true; Redraw(); return; }
            Rectangle th; int max, travel;
            if (Thumb(out th, out max, out travel) && Track.Contains(e.Location))
            {
                if (!th.Contains(e.Location)) // jump: centre the thumb on the click
                {
                    group.ScrollTo((int)((long)(e.Y - th.Height / 2 - Track.Y - Ui.S(2)) * max / travel));
                    Thumb(out th, out max, out travel);
                }
                dragThumb = true; dragOffset = e.Y - th.Y; Redraw();
                return;
            }
            if (e.Y < Panel.Y + GroupForm.HeaderH) MoveOrSize(2); // HTCAPTION
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragThumb) { dragThumb = false; Redraw(); }
            if (pressDel)
            {
                pressDel = false; Redraw();
                if (DelRect.Contains(e.Location)) group.Delete();
            }
            if (pressHist)
            {
                pressHist = false; Redraw();
                if (HistRect.Contains(e.Location)) group.ShowHistory();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); group.ScrollBy(e.Delta); }

        /// Moves or resizes the group window itself (this window follows it).
        void MoveOrSize(int hit)
        {
            group.Activate();
            Native.ReleaseCapture();
            Point c = Cursor.Position;
            var lp = (IntPtr)((c.Y << 16) | (c.X & 0xFFFF)); // where the drag starts, in screen pixels
            Native.SendMessage(group.Handle, 0xA1, (IntPtr)hit, lp); // WM_NCLBUTTONDOWN
        }
    }

    /// A window that holds notes: dropped notes are stacked top to bottom and the list
    /// scrolls when they do not fit. Only the notes are drawn by this window; the rest
    /// is see-through and shows the GroupChrome behind it.
    public class GroupForm : Floating
    {
        public GroupData Data;
        readonly App app;
        readonly Panel clip;
        readonly GroupFlow flow;
        readonly GroupChrome chrome;
        public bool Highlight;
        public static readonly int HeaderH = Ui.S(44);
        public static readonly int SideGap = Ui.S(10);
        public static readonly int RightGap = Ui.S(16);   // the slim scrollbar lives here
        public static readonly int BottomGap = Ui.S(10);
        /// Fully transparent colour: everything painted with it shows the glass behind.
        static readonly Color CutOut = Color.FromArgb(255, 3, 254);

        public GroupForm(App app, GroupData data)
        {
            this.app = app; Data = data;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(Ui.S(240), Ui.S(200));
            Bounds = new Rectangle(data.X, data.Y, data.W, data.H);
            Text = "Sticky Notes group";
            BackColor = CutOut;
            TransparencyKey = CutOut;
            Padding = new Padding(SideGap, HeaderH, RightGap, BottomGap);
            chrome = new GroupChrome(this);

            // The list is wider than the visible area by a scrollbar, so the old-style
            // scrollbar is cut off; the chrome draws a slim one instead.
            clip = new PassPanel { Dock = DockStyle.Fill, BackColor = CutOut };
            flow = new GroupFlow
            {
                // Left to right with wrapping: one note per row when narrow (a list), several
                // per row when wide (a grid).
                FlowDirection = FlowDirection.LeftToRight, WrapContents = true,
                AutoScroll = true, BackColor = CutOut, Margin = Padding.Empty, Padding = Padding.Empty
            };
            clip.Controls.Add(flow);
            clip.Resize += delegate { LayoutFlow(); };
            flow.Layout += delegate { chrome.Redraw(); };
            flow.Scroll += delegate { chrome.Redraw(); };
            Controls.Add(clip);

            VisibleChanged += delegate { SyncChrome(); };
            FormClosed += delegate { chrome.Close(); };
            Move += delegate { SyncBounds(); };
            Resize += delegate { SyncBounds(); };
            LayoutFlow();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // No Windows frame, corners or border: the chrome draws the whole look.
            int none = 1, noBorder = unchecked((int)0xFFFFFFFE);
            try { Native.DwmSetWindowAttribute(Handle, 33, ref none, 4); Native.DwmSetWindowAttribute(Handle, 34, ref noBorder, 4); } catch { }
        }

        public IEnumerable<NoteForm> Notes { get { return flow.Controls.OfType<NoteForm>(); } }

        static readonly int Gap = Ui.S(8);
        static readonly int MinColumn = Ui.S(200);

        /// How many notes fit side by side: 1 = list, 2 or more = grid.
        public int Columns { get { return Math.Max(1, (ListWidth + Gap) / (MinColumn + Gap)); } }

        int ListWidth { get { return Math.Max(Ui.S(180), ClientSize.Width - Padding.Horizontal); } }

        int NoteWidth
        {
            get { int c = Columns; return Math.Max(Ui.S(180), (ListWidth - Gap * (c - 1)) / c); }
        }

        void LayoutFlow()
        {
            // Wider than the visible area by a gap (the last column's margin) and a scrollbar,
            // both cut off, so a row of notes always fits whether the scrollbar shows or not.
            flow.Bounds = new Rectangle(0, 0, clip.Width + Gap + SystemInformation.VerticalScrollBarWidth, clip.Height);
            FitNotes();
        }

        void FitNotes()
        {
            int w = NoteWidth;
            flow.SuspendLayout();
            foreach (var n in Notes) if (n.Width != w) n.Width = w;
            flow.ResumeLayout();
        }

        /// Puts a note in the list at the given position (-1: at the end).
        public void AddNote(NoteForm n, int index)
        {
            n.TopMost = false;
            n.Group = this;
            n.TopLevel = false;
            n.Margin = new Padding(0, 0, Gap, Gap);
            n.Size = new Size(NoteWidth, n.Data.H);
            flow.Controls.Add(n);
            if (index >= 0 && index < flow.Controls.Count) flow.Controls.SetChildIndex(n, index);
            n.ApplyPin();
            n.Show();
            SyncList();
        }

        public void RemoveNote(NoteForm n)
        {
            flow.Controls.Remove(n);
            n.Group = null;
            SyncList();
        }

        /// The position a note dropped at this screen point goes to (rows read left to right).
        public int IndexAt(Point screen)
        {
            int i = 0; bool list = Columns == 1;
            foreach (Control c in flow.Controls)
            {
                var r = c.RectangleToScreen(c.ClientRectangle);
                if (list) { if (screen.Y < r.Top + r.Height / 2) return i; }
                else if (screen.Y < r.Top || (screen.Y < r.Bottom + Gap && screen.X < r.Left + r.Width / 2)) return i;
                i++;
            }
            return i;
        }

        public bool ScrollInfo(out int pos, out int max, out int view, out int content)
        {
            content = flow.DisplayRectangle.Height; view = flow.ClientSize.Height;
            pos = -flow.AutoScrollPosition.Y; max = content - view;
            return flow.Controls.Count > 0 && max > 0;
        }

        public void ScrollTo(int y)
        {
            flow.AutoScrollPosition = new Point(0, Math.Max(0, y));
            chrome.Redraw();
        }

        public void ScrollBy(int wheelDelta)
        {
            ScrollTo(-flow.AutoScrollPosition.Y - wheelDelta * Ui.S(60) / 120);
        }

        public void SetHighlight(bool on)
        {
            if (Highlight == on) return;
            Highlight = on;
            chrome.Redraw();
        }

        public void Delete() { app.DeleteGroup(this); }

        public void ShowHistory() { app.ShowHistory(); }

        void SyncList()
        {
            Data.Notes = Notes.Select(n => n.Data.Id).ToList();
            FitNotes();
            chrome.Redraw();
            app.SaveSoon();
        }

        void SyncBounds()
        {
            if (WindowState != FormWindowState.Normal) return;
            Data.X = Left; Data.Y = Top; Data.W = Width; Data.H = Height;
            app.SaveSoon();
        }

        /// Keeps the chrome around this window and directly under it in the z-order.
        void SyncChrome()
        {
            if (IsDisposed || chrome.IsDisposed) return;
            if (!Visible || WindowState == FormWindowState.Minimized) { if (chrome.Visible) chrome.Hide(); return; }
            var r = GroupChrome.Around(Bounds);
            bool resized = chrome.Size != r.Size || !chrome.Visible;
            if (!chrome.Visible) { chrome.Bounds = r; chrome.Show(); }
            // Placed right after this window (and so on top / not on top together with it).
            Native.SetWindowPos(chrome.Handle, Handle, r.X, r.Y, r.Width, r.Height, 0x0010); // SWP_NOACTIVATE
            if (resized) chrome.Redraw();
        }

        protected override void WndProc(ref Message m)
        {
            // Everything here but the notes is see-through: let the mouse reach the chrome.
            if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST: HTTRANSPARENT
            base.WndProc(ref m);
            if (m.Msg == 0x47) SyncChrome(); // WM_WINDOWPOSCHANGED
        }
    }

    /// The history: every note marked done or canceled, from all groups and the desktop,
    /// newest first. A note can be restored to the desktop from here.
    public class HistoryForm : Form
    {
        readonly App app;
        readonly ToolTip tips = new ToolTip();
        readonly Label title;
        readonly FlowLayoutPanel list;

        public HistoryForm(App app)
        {
            this.app = app;
            Text = "Sticky Notes history";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Ui.S(380), Ui.S(520));
            MinimumSize = new Size(Ui.S(300), Ui.S(260));
            BackColor = ColorTranslator.FromHtml("#F2F4F9");
            Font = new Font("Segoe UI", 9f);

            list = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, BackColor = BackColor,
                Padding = new Padding(Ui.S(12), Ui.S(4), Ui.S(12), Ui.S(12))
            };
            list.Resize += delegate { SizeRows(); };

            var top = new Panel { Dock = DockStyle.Top, Height = Ui.S(48), BackColor = BackColor };
            title = new Label { Text = "History", Font = new Font("Segoe UI Semibold", 10.5f), AutoSize = true, Location = new Point(Ui.S(14), Ui.S(13)) };
            var refresh = new IconButton("", "Refresh the list", tips);
            refresh.Click += delegate { Reload(); };
            top.Controls.Add(title); top.Controls.Add(refresh);
            top.Resize += delegate { refresh.Location = new Point(top.Width - refresh.Width - Ui.S(10), (top.Height - refresh.Height) / 2); };

            Controls.Add(list); // added before the top bar so the bar docks above it
            Controls.Add(top);
        }

        /// Rebuilds the list from the notes that are done or canceled now.
        public void Reload()
        {
            var items = app.ClosedNotes();
            title.Text = "History (" + items.Count + ")";
            list.SuspendLayout();
            foreach (Control c in list.Controls.Cast<Control>().ToArray()) c.Dispose();
            list.Controls.Clear();
            if (items.Count == 0)
                list.Controls.Add(new Label
                {
                    Text = "No done or canceled notes yet.", AutoSize = true, Margin = new Padding(Ui.S(2), Ui.S(10), 0, 0),
                    ForeColor = ColorTranslator.FromHtml("#2B313C")
                });
            foreach (var n in items) list.Controls.Add(MakeRow(n));
            list.ResumeLayout();
            SizeRows();
        }

        void SizeRows()
        {
            int w = Math.Max(Ui.S(200), list.ClientSize.Width - list.Padding.Horizontal);
            foreach (Control c in list.Controls) if (c is Panel) c.Width = w;
        }

        Panel MakeRow(NoteData n)
        {
            var pal = Palette.Get(n.Color);
            bool done = n.Status == "done";
            var row = new Panel { BackColor = pal.Body, Height = Ui.S(60), Margin = new Padding(0, 0, 0, Ui.S(8)) };

            var status = new Label
            {
                Text = done ? "" : "", Font = new Font("Segoe MDL2 Assets", 10f),
                ForeColor = done ? ColorTranslator.FromHtml("#2E7D32") : ColorTranslator.FromHtml("#B23B3B"),
                TextAlign = ContentAlignment.MiddleCenter
            };
            tips.SetToolTip(status, done ? "Done" : "Canceled");

            string first = FirstLine(n.Text);
            var text = new Label
            {
                Text = first, AutoEllipsis = true, Font = new Font("Segoe UI", 10f), ForeColor = pal.Text,
                RightToLeft = NoteForm.IsRtlText(first) ? RightToLeft.Yes : RightToLeft.No
            };
            var when = new Label
            {
                Text = (done ? "Done" : "Canceled") + "  ·  " + (n.ClosedAt ?? ""),
                Font = new Font("Segoe UI", 8.5f), ForeColor = pal.Text, AutoEllipsis = true
            };

            var restore = new IconButton("", "Restore to the desktop", tips) { ForeColor = pal.Text };
            restore.Click += delegate { app.RestoreNote(n); BeginInvoke(new Action(Reload)); };

            row.Controls.Add(status); row.Controls.Add(text); row.Controls.Add(when); row.Controls.Add(restore);
            row.Resize += delegate
            {
                int h = row.ClientSize.Height, w = row.ClientSize.Width;
                status.SetBounds(0, 0, Ui.S(34), h);
                restore.Location = new Point(w - restore.Width - Ui.S(6), (h - restore.Height) / 2);
                int x = Ui.S(34), tw = Math.Max(Ui.S(40), restore.Left - x - Ui.S(6));
                text.SetBounds(x, Ui.S(9), tw, Ui.S(22));
                when.SetBounds(x, Ui.S(31), tw, Ui.S(18));
            };
            return row;
        }

        static string FirstLine(string t)
        {
            foreach (var line in (t ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var s = line.Trim();
                if (s.Length > 0) return s;
            }
            return "(empty note)";
        }
    }

    public class App : ApplicationContext
    {
        readonly List<NoteData> notes;
        readonly List<NoteForm> forms = new List<NoteForm>();
        readonly List<GroupData> groups;
        readonly List<GroupForm> groupForms = new List<GroupForm>();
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

            groups = Store.LoadGroups();
            var grouped = new HashSet<string>(groups.Where(g => g.Notes != null).SelectMany(g => g.Notes));
            foreach (var n in notes) if (!IsClosedNote(n)) Open(n, false, !grouped.Contains(n.Id));
            foreach (var g in groups) OpenGroup(g);
            if (!notes.Any(n => !IsClosedNote(n))) NewNote(null);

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
            m.Items.Add("New group", null, delegate { NewGroup(); });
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
            // Grouped notes are part of their group's window.
            var windows = forms.Where(n => n.Group == null).Cast<Floating>().Concat(groupForms).ToList();
            foreach (var f in windows)
            {
                if (f.IsDisposed) continue;
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                if (!f.Visible) f.Show();
                if (f.AlwaysOnTop)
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

        void Open(NoteData n, bool focus, bool show = true)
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
            if (!show) return; // it is shown inside its group
            f.Show();
            if (focus) { f.Activate(); f.FocusText(); }
        }

        void OpenGroup(GroupData g)
        {
            var rect = new Rectangle(g.X, g.Y, Math.Max(g.W, Ui.S(240)), Math.Max(g.H, Ui.S(200)));
            if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(rect.X, rect.Y, rect.Width, Ui.S(30)))))
            {
                var wa = Screen.PrimaryScreen.WorkingArea;
                rect.Location = new Point(wa.Left + Ui.S(40), wa.Top + Ui.S(40));
            }
            g.X = rect.X; g.Y = rect.Y; g.W = rect.Width; g.H = rect.Height;
            var ids = g.Notes ?? new List<string>();
            var gf = new GroupForm(this, g);
            groupForms.Add(gf);
            foreach (var id in ids.ToList())
            {
                var nf = forms.FirstOrDefault(x => x.Data.Id == id && x.Group == null);
                if (nf != null) gf.AddNote(nf, -1);
            }
            g.Notes = gf.Notes.Select(x => x.Data.Id).ToList(); // drops ids of notes that are gone
            gf.Show();
        }

        public void NewGroup()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int k = groupForms.Count % 6;
            CreateGroup(new Rectangle(wa.Left + Ui.S(60) + k * Ui.S(24), wa.Top + Ui.S(60) + k * Ui.S(24), Ui.S(340), Ui.S(520))).Activate();
        }

        GroupForm CreateGroup(Rectangle r)
        {
            var g = new GroupData { Id = Guid.NewGuid().ToString("N"), Notes = new List<string>(), X = r.X, Y = r.Y, W = r.Width, H = r.Height };
            groups.Add(g);
            OpenGroup(g);
            SaveSoon();
            return groupForms[groupForms.Count - 1];
        }

        /// Makes a new group where the note is and puts the note in it (and a second note under it).
        public void GroupFromNote(NoteForm n, NoteForm second)
        {
            if (n.Group != null) return;
            // Sized so the note keeps its width and sits where it was.
            int w = n.Width + Ui.S(24) + SystemInformation.VerticalScrollBarWidth;
            var g = CreateGroup(new Rectangle(n.Left - Ui.S(12), n.Top - Ui.S(40), w, Math.Max(Ui.S(520), n.Height + Ui.S(60))));
            g.AddNote(n, -1);
            if (second != null && second.Group == null) g.AddNote(second, -1);
            g.Activate();
            (second ?? n).FocusText();
        }

        /// The desktop note (not in a group) under this screen point, other than the one dragged.
        NoteForm NoteAt(Point screen, NoteForm except)
        {
            return forms.FirstOrDefault(f => f != except && !f.IsDisposed && f.Group == null && f.Visible && f.Bounds.Contains(screen));
        }

        /// Removes the group; its notes go back to the desktop next to where it was.
        public void DeleteGroup(GroupForm g)
        {
            var inside = g.Notes.ToList();
            if (inside.Count > 0)
            {
                var r = MessageBox.Show(g, "Delete this group?\n\nIts " + inside.Count + " note(s) stay on the desktop.",
                    "Sticky Notes", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            Point at = g.Location;
            for (int i = 0; i < inside.Count; i++)
                TakeOut(inside[i], new Point(at.X + i * Ui.S(24), at.Y + i * Ui.S(24)));
            groups.Remove(g.Data);
            groupForms.Remove(g);
            g.Close();
            SaveNow();
        }

        /// Takes a note out of its group and makes it a desktop window again at this screen point.
        public void TakeOut(NoteForm n, Point at)
        {
            if (n.Group == null) return;
            // Its desktop size, read before the window events below overwrite it.
            var size = new Size(Math.Max(n.Data.W, Ui.S(180)), Math.Max(n.Data.H, Ui.S(140)));
            n.Group.RemoveNote(n);
            n.TopLevel = true;
            n.Bounds = new Rectangle(at, size);
            n.ApplyPin();
            n.Show();
            n.Activate();
        }

        GroupForm GroupAt(Point screen)
        {
            return groupForms.FirstOrDefault(g => !g.IsDisposed && g.Visible && g.Bounds.Contains(screen));
        }

        /// While a note is dragged: light up the group it would land in.
        public void DragHover(NoteForm n)
        {
            var target = GroupAt(Cursor.Position);
            foreach (var g in groupForms) g.SetHighlight(g == target);
            var note = target == null ? NoteAt(Cursor.Position, n) : null;
            foreach (var f in forms) if (!f.IsDisposed) f.SetDropHighlight(f == note);
        }

        /// A note was dragged and let go: over a group it goes in; over another note both make a new group.
        public void Dropped(NoteForm n, bool moved)
        {
            foreach (var g in groupForms) g.SetHighlight(false);
            foreach (var f in forms) if (!f.IsDisposed) f.SetDropHighlight(false);
            if (!moved || n.IsDisposed || n.Group != null) return;
            var target = GroupAt(Cursor.Position);
            if (target != null)
            {
                target.AddNote(n, target.IndexAt(Cursor.Position));
                n.FocusText();
                return;
            }
            // Dropped on another note: the two become a new group, that note first.
            var under = NoteAt(Cursor.Position, n);
            if (under != null) GroupFromNote(under, n);
        }

        public void NewNote(NoteForm from)
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int x, y;
            if (from != null && from.Group != null) { x = from.Group.Left + Ui.S(30); y = from.Group.Top + Ui.S(30); }
            else if (from != null) { x = from.Left + Ui.S(30); y = from.Top + Ui.S(30); }
            else { x = wa.Right - Ui.S(340) - (forms.Count % 6) * Ui.S(24); y = wa.Top + Ui.S(40) + (forms.Count % 6) * Ui.S(24); }
            var color = from != null ? Palette.All[(Array.IndexOf(Palette.All, Palette.Get(from.Data.Color)) + 1) % Palette.All.Length].Name
                                     : Palette.All[forms.Count % Palette.All.Length].Name;
            var n = new NoteData { Id = Guid.NewGuid().ToString("N"), Text = "", Color = color, X = x, Y = y, W = Ui.S(300), H = Ui.S(280) };
            notes.Add(n);
            if (from != null && from.Group != null)
            {
                // A note added from a grouped note goes into the same group, right under it.
                var g = from.Group;
                Open(n, false, false);
                var f = forms[forms.Count - 1];
                g.AddNote(f, g.Notes.ToList().IndexOf(from) + 1);
                f.FocusText();
            }
            else Open(n, true);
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
            if (f.Group != null) { f.Group.RemoveNote(f); f.Dispose(); }
            else f.Close();
            SaveNow();
        }

        static bool IsClosedNote(NoteData n) { return !string.IsNullOrEmpty(n.Status); }

        /// Marks a note done or canceled: it leaves the desktop or group and goes to the history.
        public void CloseNote(NoteForm f, string status)
        {
            f.Data.Status = status;
            f.Data.ClosedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            forms.Remove(f);
            if (f.Group != null) { f.Group.RemoveNote(f); f.Dispose(); }
            else f.Close();
            SaveNow();
            if (history != null && !history.IsDisposed) history.Reload();
        }

        /// The closed notes from every group and the desktop, newest first.
        public List<NoteData> ClosedNotes()
        {
            return notes.Where(IsClosedNote).OrderByDescending(n => n.ClosedAt ?? "").ToList();
        }

        /// Reopens a closed note as a desktop note, where it was last.
        public void RestoreNote(NoteData n)
        {
            if (!IsClosedNote(n)) return;
            n.Status = null; n.ClosedAt = null;
            Open(n, true);
            SaveNow();
        }

        HistoryForm history;

        public void ShowHistory()
        {
            if (history == null || history.IsDisposed) history = new HistoryForm(this);
            history.Reload();
            if (!history.Visible) history.Show();
            history.Activate();
        }

        public void ShowAll()
        {
            if (forms.Count == 0) { NewNote(null); return; }
            foreach (var g in groupForms) { g.Show(); g.Activate(); }
            foreach (var f in forms.Where(x => x.Group == null))
            {
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                f.Show(); f.Activate();
            }
        }

        public void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }

        void SaveNow()
        {
            try { Store.Save(notes, groups); } catch (Exception ex) { tray.ShowBalloonTip(3000, "Sticky Notes", "Could not save notes: " + ex.Message, ToolTipIcon.Error); }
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
