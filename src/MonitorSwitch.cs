// MonitorSwitch - turn monitors on/off and pick the main display from any screen.
// Open it: the button on every screen's taskbar, Ctrl+Alt+M, the tray icon, or the Start menu.
// CLI: --list | --only NAME | --set NAME1,NAME2 | --all | --primary NAME | --settings | --snapshot FILE.png
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class Ccd
{
    [StructLayout(LayoutKind.Sequential)] public struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] public struct SOURCE { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct TARGET { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology; public uint rotation; public uint scaling; public uint refreshNum; public uint refreshDen; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct PATH { public SOURCE source; public TARGET target; public uint flags; }
    // Full 64-byte mode record so it can be passed back to Windows unchanged.
    [StructLayout(LayoutKind.Explicit, Size = 64)] public struct MODE
    {
        [FieldOffset(0)] public uint infoType; [FieldOffset(4)] public uint id; [FieldOffset(8)] public LUID adapterId;
        [FieldOffset(16)] public uint width; [FieldOffset(20)] public uint height; [FieldOffset(24)] public uint pixelFormat;
        [FieldOffset(28)] public int posX; [FieldOffset(32)] public int posY;
        [FieldOffset(16)] ulong r0; [FieldOffset(24)] ulong r1; [FieldOffset(32)] ulong r2; [FieldOffset(40)] ulong r3; [FieldOffset(48)] ulong r4; [FieldOffset(56)] ulong r5;
    }
    [StructLayout(LayoutKind.Sequential)] public struct HEADER { public int type; public uint size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TARGET_NAME { public HEADER header; public uint flags; public uint outputTechnology; public ushort edidManufactureId; public ushort edidProductCodeId; public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string devicePath; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SOURCE_NAME { public HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string gdiName; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH[] paths, ref uint numModes, [Out] MODE[] modes, IntPtr topologyId);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPaths, PATH[] paths, uint numModes, MODE[] modes, uint flags);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TARGET_NAME req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SOURCE_NAME req);

    const uint QDC_ALL_PATHS = 1, QDC_ONLY_ACTIVE = 2;
    const uint SDC_TOPOLOGY_SUPPLIED = 0x10, SDC_USE_SUPPLIED = 0x20, SDC_APPLY = 0x80,
               SDC_SAVE_TO_DATABASE = 0x200, SDC_ALLOW_CHANGES = 0x400, SDC_ALLOW_PATH_ORDER_CHANGES = 0x2000;
    const uint ACTIVE = 1, INVALID = 0xFFFFFFFF;

    public class Monitor
    {
        public string Name; public LUID Adapter; public uint TargetId; public bool Active; public bool Primary; public string Gdi; public int X;
        public string Key { get { return Adapter.Low + ":" + Adapter.High + ":" + TargetId; } }
    }

    static string TKey(PATH p) { return p.target.adapterId.Low + ":" + p.target.adapterId.High + ":" + p.target.id; }
    static string SKey(PATH p) { return p.source.adapterId.Low + ":" + p.source.adapterId.High + ":" + p.source.id; }

    static void Query(uint flags, out PATH[] paths, out MODE[] modes)
    {
        for (int attempt = 0; ; attempt++)
        {
            uint np, nm;
            int r = GetDisplayConfigBufferSizes(flags, out np, out nm);
            if (r != 0) throw new Exception("GetDisplayConfigBufferSizes failed: " + r);
            paths = new PATH[np]; modes = new MODE[nm];
            r = QueryDisplayConfig(flags, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (r == 122 && attempt < 5) continue;
            if (r != 0) throw new Exception("QueryDisplayConfig failed: " + r);
            Array.Resize(ref paths, (int)np); Array.Resize(ref modes, (int)nm);
            return;
        }
    }

    static string FriendlyName(LUID adapter, uint id)
    {
        var n = new TARGET_NAME();
        n.header.type = 2; n.header.size = (uint)Marshal.SizeOf(typeof(TARGET_NAME)); n.header.adapterId = adapter; n.header.id = id;
        if (DisplayConfigGetDeviceInfo(ref n) == 0 && !string.IsNullOrEmpty(n.friendlyName)) return n.friendlyName;
        return "Display " + id;
    }

    static string GdiName(LUID adapter, uint sourceId)
    {
        var n = new SOURCE_NAME();
        n.header.type = 1; n.header.size = (uint)Marshal.SizeOf(typeof(SOURCE_NAME)); n.header.adapterId = adapter; n.header.id = sourceId;
        return DisplayConfigGetDeviceInfo(ref n) == 0 ? n.gdiName : null;
    }

    public static List<Monitor> List()
    {
        PATH[] all; MODE[] am; Query(QDC_ALL_PATHS, out all, out am);
        PATH[] act; MODE[] modes; Query(QDC_ONLY_ACTIVE, out act, out modes);
        var result = new Dictionary<string, Monitor>();
        foreach (var p in all)
        {
            if (p.target.targetAvailable == 0 || result.ContainsKey(TKey(p))) continue;
            result[TKey(p)] = new Monitor { Adapter = p.target.adapterId, TargetId = p.target.id, X = int.MaxValue, Name = FriendlyName(p.target.adapterId, p.target.id) };
        }
        foreach (var p in act)
        {
            Monitor m;
            if (!result.TryGetValue(TKey(p), out m)) continue;
            m.Active = true;
            m.Gdi = GdiName(p.source.adapterId, p.source.id);
            if (p.source.modeInfoIdx < modes.Length && modes[p.source.modeInfoIdx].infoType == 1)
            {
                var sm = modes[p.source.modeInfoIdx];
                m.X = sm.posX; m.Primary = sm.posX == 0 && sm.posY == 0;
            }
        }
        var list = result.Values.ToList();
        foreach (var g in list.GroupBy(x => x.Name).Where(g => g.Count() > 1)) { int i = 1; foreach (var m in g) m.Name += " #" + (i++); }
        return list.OrderBy(m => m.Name).ToList();
    }

    public static void Apply(IEnumerable<Monitor> wanted)
    {
        var want = wanted.ToList();
        if (want.Count == 0) throw new Exception("At least one monitor has to stay on.");
        PATH[] all; MODE[] am; Query(QDC_ALL_PATHS, out all, out am);
        PATH[] act; MODE[] actModes; Query(QDC_ONLY_ACTIVE, out act, out actModes);
        var chosen = new List<PATH>(); var used = new HashSet<string>();
        foreach (var m in want)
            foreach (var p in act)
                if (TKey(p) == m.Key && !used.Contains(SKey(p))) { chosen.Add(p); used.Add(SKey(p)); break; }
        foreach (var m in want)
        {
            if (chosen.Any(p => TKey(p) == m.Key)) continue;
            foreach (var p in all)
                if (TKey(p) == m.Key && p.target.targetAvailable != 0 && !used.Contains(SKey(p))) { chosen.Add(p); used.Add(SKey(p)); break; }
        }
        var arr = chosen.Select(p => { p.flags = ACTIVE; p.source.modeInfoIdx = INVALID; p.target.modeInfoIdx = INVALID; return p; }).ToArray();
        int r = SetDisplayConfig((uint)arr.Length, arr, 0, null, SDC_APPLY | SDC_TOPOLOGY_SUPPLIED | SDC_ALLOW_PATH_ORDER_CHANGES);
        if (r != 0) r = SetDisplayConfig((uint)arr.Length, arr, 0, null, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
        if (r != 0) throw new Exception("Windows refused that monitor setup (error " + r + ").");
    }

    // Make one active monitor the main display by shifting the desktop so it sits at 0,0.
    public static void SetPrimary(string key)
    {
        PATH[] act; MODE[] modes; Query(QDC_ONLY_ACTIVE, out act, out modes);
        int idx = -1;
        foreach (var p in act) if (TKey(p) == key) { idx = (int)p.source.modeInfoIdx; break; }
        if (idx < 0 || idx >= modes.Length) throw new Exception("That monitor isn't on.");
        int dx = modes[idx].posX, dy = modes[idx].posY;
        if (dx == 0 && dy == 0) return;
        for (int i = 0; i < modes.Length; i++)
            if (modes[i].infoType == 1) { modes[i].posX -= dx; modes[i].posY -= dy; }
        int r = SetDisplayConfig((uint)act.Length, act, (uint)modes.Length, modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES);
        if (r != 0) throw new Exception("Couldn't change the main display (error " + r + ").");
    }
}

static class Win
{
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);

    // Open Windows Settings > Display and move the window onto the given screen.
    public static void OpenDisplaySettingsOn(Screen target)
    {
        Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        var wa = target.WorkingArea;
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(150);
            IntPtr h = FindWindow("ApplicationFrameWindow", "Settings");
            if (h == IntPtr.Zero) continue;
            if (IsZoomed(h)) ShowWindow(h, 9 /*restore*/);
            int w = Math.Min(1280, wa.Width - 40), ht = Math.Min(900, wa.Height - 40);
            SetWindowPos(h, IntPtr.Zero, wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - ht) / 2, w, ht, 0x0040 /*SHOWWINDOW*/);
            SetForegroundWindow(h);
            return;
        }
    }
}

class Popup : Form
{
    static readonly Color Bg = Color.FromArgb(32, 32, 32), Card = Color.FromArgb(45, 45, 45), CardHover = Color.FromArgb(56, 56, 56),
        Accent = Color.FromArgb(76, 194, 255), TextC = Color.White, Dim = Color.FromArgb(165, 165, 165), Off = Color.FromArgb(85, 85, 85);
    const int W = 380, Pad = 16, RowH = 58;
    static readonly Font FTitle = new Font("Segoe UI Semibold", 13f), FName = new Font("Segoe UI Semibold", 10.5f),
        FSub = new Font("Segoe UI", 8.5f), FBtn = new Font("Segoe UI", 9.5f);

    List<Ccd.Monitor> mons = new List<Ccd.Monitor>();
    readonly HashSet<string> sel = new HashSet<string>();
    string main;          // key of the monitor that should be the main display
    string here;          // key of the monitor the popup was opened on
    Screen screen;
    string status = "";
    readonly List<Hit> hits = new List<Hit>();
    Point mouse = new Point(-1, -1);

    class Hit { public Rectangle R; public Action Do; public string Id; }

    public Popup()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Bg; DoubleBuffered = true; Width = W; KeyPreview = true;
        Deactivate += (s, e) => Hide();
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); if (e.KeyCode == Keys.Enter) Commit(); };
        MouseMove += (s, e) => { mouse = e.Location; Invalidate(); };
        MouseLeave += (s, e) => { mouse = new Point(-1, -1); Invalidate(); };
        MouseClick += (s, e) => { var h = hits.LastOrDefault(x => x.R.Contains(e.Location)); if (h != null) h.Do(); };
        MouseDoubleClick += (s, e) => { var h = hits.FirstOrDefault(x => x.Id != null && x.Id.StartsWith("row:") && x.R.Contains(e.Location));
            if (h != null) { sel.Clear(); sel.Add(h.Id.Substring(4)); main = h.Id.Substring(4); Commit(); } };
    }

    protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; cp.ExStyle |= 0x80; return cp; } }

    public void Reload(Screen on)
    {
        screen = on;
        try { mons = Ccd.List(); status = ""; } catch (Exception ex) { mons = new List<Ccd.Monitor>(); status = ex.Message; }
        sel.Clear(); foreach (var m in mons.Where(m => m.Active)) sel.Add(m.Key);
        var p = mons.FirstOrDefault(m => m.Primary); main = p != null ? p.Key : null;
        var h = mons.FirstOrDefault(m => m.Gdi != null && m.Gdi.Equals(on.DeviceName, StringComparison.OrdinalIgnoreCase)); here = h != null ? h.Key : null;
        Height = Pad + 34 + 22 + mons.Count * (RowH + 8) + 8 + 38 + 10 + 40 + 10 + 34 + 26 + Pad;
        Invalidate();
    }

    public void ShowOnCursorScreen()
    {
        var cur = Cursor.Position;
        var s = Screen.FromPoint(cur);
        Reload(s);
        var wa = s.WorkingArea;
        int x = Math.Max(wa.Left + 8, Math.Min(cur.X - Width / 2, wa.Right - Width - 8));
        int y = Math.Max(wa.Top + 8, Math.Min(cur.Y - Height - 12, wa.Bottom - Height - 8));
        if (cur.Y < wa.Top + wa.Height / 2) y = Math.Min(cur.Y + 12, wa.Bottom - Height - 8); // taskbar at top
        Location = new Point(x, y);
        Show(); Activate(); Win.SetForegroundWindow(Handle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; hits.Clear();
        using (var pen = new Pen(Color.FromArgb(70, 70, 70))) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        int y = Pad;
        TextRenderer.DrawText(g, "Monitors", FTitle, new Point(Pad - 2, y), TextC);
        DrawBtn(g, new Rectangle(W - Pad - 28, y + 2, 28, 28), "✕", false, "close", () => Hide());
        y += 34;
        TextRenderer.DrawText(g, "Click to switch on/off, then Apply. Set main applies instantly.", FSub, new Point(Pad, y), Dim);
        y += 22;

        foreach (var m in mons)
        {
            var r = new Rectangle(Pad, y, W - Pad * 2, RowH);
            bool on = sel.Contains(m.Key), hov = r.Contains(mouse);
            using (var path = Round(r, 8)) using (var b = new SolidBrush(hov ? CardHover : Card)) g.FillPath(b, path);
            if (on) using (var path = Round(new Rectangle(r.X, r.Y + 12, 4, r.Height - 24), 2)) using (var b = new SolidBrush(Accent)) g.FillPath(b, path);
            var mk = m.Key;
            hits.Add(new Hit { R = r, Id = "row:" + mk, Do = () => Toggle(mk) });

            TextRenderer.DrawText(g, m.Name, FName, new Point(r.X + 14, r.Y + 8), on ? TextC : Dim);
            var bits = new List<string>();
            bits.Add(m.Active ? "On" : "Off");
            if (m.Primary) bits.Add("main");
            if (m.Key == here) bits.Add("this screen");
            TextRenderer.DrawText(g, string.Join("  ·  ", bits), FSub, new Point(r.X + 14, r.Y + 32), Dim);

            // switch
            var sw = new Rectangle(r.Right - 56, r.Y + (RowH - 22) / 2, 42, 22);
            using (var path = Round(sw, 11)) using (var b = new SolidBrush(on ? Accent : Off)) g.FillPath(b, path);
            using (var b = new SolidBrush(on ? Color.Black : Color.FromArgb(210, 210, 210))) g.FillEllipse(b, on ? sw.Right - 18 : sw.X + 4, sw.Y + 4, 14, 14);

            // main-display pill (only for monitors that will be on)
            if (on)
            {
                bool isMain = main == mk;
                var pr = new Rectangle(sw.X - 74, r.Y + (RowH - 26) / 2, 64, 26);
                Pill(g, pr, isMain ? "★ Main" : "Set main", isMain, () => { if (main != mk) { main = mk; Commit(); } });
            }
            y += RowH + 8;
        }
        y += 8;

        int half = (W - Pad * 2 - 8) / 2;
        DrawBtn(g, new Rectangle(Pad, y, half, 38), "All on", false, "all", () => { foreach (var m in mons) sel.Add(m.Key); Invalidate(); });
        DrawBtn(g, new Rectangle(Pad + half + 8, y, half, 38), "Only this screen", false, "only", () =>
        {
            if (here == null) { status = "Can't tell which screen this is."; Invalidate(); return; }
            sel.Clear(); sel.Add(here); main = here; Invalidate();
        });
        y += 38 + 10;
        DrawBtn(g, new Rectangle(Pad, y, W - Pad * 2, 40), "Apply", true, "apply", Commit);
        y += 40 + 10;
        DrawBtn(g, new Rectangle(Pad, y, W - Pad * 2, 34), "Open Windows display settings on this screen", false, "settings", () =>
        {
            Hide(); var s = screen; new Thread(() => Win.OpenDisplaySettingsOn(s)).Start();
        });
        y += 34 + 6;
        TextRenderer.DrawText(g, status, FSub, new Rectangle(Pad, y, W - Pad * 2, 20), Color.FromArgb(255, 160, 120), TextFormatFlags.EndEllipsis);
    }

    void Toggle(string key)
    {
        if (sel.Contains(key)) { if (sel.Count > 1) sel.Remove(key); else status = "At least one monitor has to stay on."; }
        else sel.Add(key);
        if (main == null || !sel.Contains(main)) main = sel.Contains(here ?? "") ? here : sel.FirstOrDefault();
        Invalidate();
    }

    void Commit()
    {
        try
        {
            var want = mons.Where(m => sel.Contains(m.Key)).ToList();
            var before = mons.Where(m => m.Active).ToList();
            var beforeMain = mons.FirstOrDefault(m => m.Primary);
            bool topologyChanges = mons.Any(m => m.Active != sel.Contains(m.Key));
            bool mainChanges = main != null && want.Count > 1 && (beforeMain == null || beforeMain.Key != main);
            if (!topologyChanges && !mainChanges) { Hide(); return; }
            if (topologyChanges) { Ccd.Apply(want); Thread.Sleep(1500); }
            if (mainChanges) Ccd.SetPrimary(main);
            Hide();
            // Like Windows: if nobody confirms within 15 s (e.g. you can't see any screen), switch back.
            KeepDialog.Ask(() =>
            {
                try
                {
                    Ccd.Apply(before); Thread.Sleep(1500);
                    if (beforeMain != null && before.Count > 1) Ccd.SetPrimary(beforeMain.Key);
                }
                catch { }
            });
        }
        catch (Exception ex) { status = ex.Message; Invalidate(); }
    }

    void DrawBtn(Graphics g, Rectangle r, string text, bool primary, string id, Action a)
    {
        bool hov = r.Contains(mouse);
        var c = primary ? (hov ? Color.FromArgb(110, 208, 255) : Accent) : (hov ? CardHover : Card);
        using (var path = Round(r, 6)) using (var b = new SolidBrush(c)) g.FillPath(b, path);
        TextRenderer.DrawText(g, text, FBtn, r, primary ? Color.Black : TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        hits.Add(new Hit { R = r, Do = a, Id = id });
    }

    void Pill(Graphics g, Rectangle r, string text, bool active, Action a)
    {
        bool hov = r.Contains(mouse);
        using (var path = Round(r, 13))
        {
            if (active) using (var b = new SolidBrush(Color.FromArgb(40, 76, 194, 255))) g.FillPath(b, path);
            else if (hov) using (var b = new SolidBrush(Color.FromArgb(70, 70, 70))) g.FillPath(b, path);
            using (var pen = new Pen(active ? Accent : Color.FromArgb(95, 95, 95))) g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, text, FSub, r, active ? Accent : TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        hits.Add(new Hit { R = r, Do = a, Id = "pill" });
    }

    static GraphicsPath Round(Rectangle r, int rad)
    {
        var gp = new GraphicsPath(); int d = rad * 2;
        gp.AddArc(r.X, r.Y, d, d, 180, 90); gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90); gp.CloseFigure(); return gp;
    }
}

// "Keep these display settings?" box shown on every active screen after a change.
class KeepDialog : Form
{
    static readonly List<KeepDialog> open = new List<KeepDialog>();
    static System.Windows.Forms.Timer timer;
    static int secondsLeft;
    static Action revert;
    readonly Label countdown;

    public static void Ask(Action revertAction)
    {
        CloseAll();
        revert = revertAction; secondsLeft = 15;
        foreach (var sc in Screen.AllScreens)
        {
            var d = new KeepDialog();
            d.Location = new Point(sc.WorkingArea.X + (sc.WorkingArea.Width - d.Width) / 2, sc.WorkingArea.Y + (sc.WorkingArea.Height - d.Height) / 2);
            open.Add(d); d.Show();
        }
        if (open.Count > 0) open[0].Activate();
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) =>
        {
            secondsLeft--;
            foreach (var d in open) d.UpdateText();
            if (secondsLeft <= 0) { var r = revert; CloseAll(); if (r != null) r(); }
        };
        timer.Start();
    }

    static void CloseAll()
    {
        if (timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
        foreach (var d in open.ToList()) d.Close();
        open.Clear(); revert = null;
    }

    KeepDialog()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(32, 32, 32); Size = new Size(420, 150); Font = new Font("Segoe UI", 10f);
        var title = new Label { Text = "Keep these display settings?", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 13f), Location = new Point(20, 16), AutoSize = true };
        countdown = new Label { ForeColor = Color.FromArgb(170, 170, 170), Location = new Point(20, 50), Size = new Size(380, 22) };
        var keepBtn = new Button { Text = "Keep changes", Location = new Point(20, 92), Size = new Size(180, 38), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(76, 194, 255), ForeColor = Color.Black };
        var revertBtn = new Button { Text = "Revert", Location = new Point(220, 92), Size = new Size(180, 38), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(50, 50, 50), ForeColor = Color.White };
        keepBtn.FlatAppearance.BorderSize = 0; revertBtn.FlatAppearance.BorderSize = 0;
        keepBtn.Click += (s, e) => CloseAll();
        revertBtn.Click += (s, e) => { var r = revert; CloseAll(); if (r != null) r(); };
        Controls.Add(title); Controls.Add(countdown); Controls.Add(keepBtn); Controls.Add(revertBtn);
        Paint += (s, e) => { using (var p = new Pen(Color.FromArgb(76, 194, 255))) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
        UpdateText();
    }

    void UpdateText() { countdown.Text = "Switching back in " + secondsLeft + " seconds if you don't confirm."; }
}

// A small always-on-top button that sits on the taskbar of every screen that's on.
class ScreenButton : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public readonly string ScreenName;
    public string MonitorName;
    readonly Action onClick; readonly Action<ScreenButton> onMoved;
    Point down; bool pressed, dragging, hover;
    public bool UserPlaced;

    public ScreenButton(string screenName, Action click, Action<ScreenButton> moved)
    {
        ScreenName = screenName; onClick = click; onMoved = moved;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        Size = new Size(44, 32); BackColor = Color.FromArgb(44, 44, 44); DoubleBuffered = true; Cursor = Cursors.Hand;
        using (var gp = RoundRect(new Rectangle(0, 0, Width, Height), 7)) Region = new Region(gp);
        var tip = new ToolTip(); tip.SetToolTip(this, "Monitors - click to switch, drag to move");
        MouseEnter += (s, e) => { hover = true; Invalidate(); };
        MouseLeave += (s, e) => { hover = false; Invalidate(); };
        MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { pressed = true; dragging = false; down = e.Location; } };
        MouseMove += (s, e) =>
        {
            if (!pressed) return;
            if (!dragging && (Math.Abs(e.X - down.X) > 4 || Math.Abs(e.Y - down.Y) > 4)) dragging = true;
            if (dragging) Location = new Point(Cursor.Position.X - down.X, Cursor.Position.Y - down.Y);
        };
        MouseUp += (s, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            pressed = false;
            if (dragging) { dragging = false; UserPlaced = true; onMoved(this); } else onClick();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Monitors panel", null, (s, e) => onClick());
        menu.Items.Add("Put button back in default spot", null, (s, e) => { UserPlaced = false; onMoved(this); });
        ContextMenuStrip = menu;
    }

    protected override CreateParams CreateParams
    { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80 | 0x8; return cp; } }
    protected override bool ShowWithoutActivation { get { return true; } }

    public void KeepOnTop() { SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(hover ? Color.FromArgb(70, 70, 70) : Color.FromArgb(44, 44, 44))) g.FillRectangle(b, ClientRectangle);
        using (var pen = new Pen(Color.FromArgb(90, 90, 90))) using (var gp = RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), 7)) g.DrawPath(pen, gp);
        var blue = Color.FromArgb(76, 194, 255);
        using (var b = new SolidBrush(blue)) { g.FillRectangle(b, 9, 9, 11, 8); g.FillRectangle(b, 24, 9, 11, 8); }
        using (var pen = new Pen(Color.White, 1.5f)) { g.DrawRectangle(pen, 9, 9, 11, 8); g.DrawRectangle(pen, 24, 9, 11, 8); }
        using (var b = new SolidBrush(Color.White)) { g.FillRectangle(b, 13, 18, 3, 3); g.FillRectangle(b, 28, 18, 3, 3); g.FillRectangle(b, 9, 21, 26, 2); }
    }

    public static GraphicsPath RoundRect(Rectangle r, int rad)
    {
        var gp = new GraphicsPath(); int d = rad * 2;
        gp.AddArc(r.X, r.Y, d, d, 180, 90); gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90); gp.CloseFigure(); return gp;
    }
}

// Keeps one ScreenButton on every active screen; follows monitors being switched on/off.
class ScreenButtons
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);
    struct RECT { public int L, T, R, B; }

    readonly Dictionary<string, ScreenButton> buttons = new Dictionary<string, ScreenButton>();
    readonly Action open;
    readonly string posFile = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorSwitch", "positions.txt");
    readonly Dictionary<string, Point> saved = new Dictionary<string, Point>();
    string layoutSig = "";
    readonly System.Windows.Forms.Timer timer;

    public ScreenButtons(Action openPanel)
    {
        open = openPanel;
        try { foreach (var line in System.IO.File.ReadAllLines(posFile)) { var p = line.Split('|'); saved[p[0]] = new Point(int.Parse(p[1]), int.Parse(p[2])); } } catch { }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => { layoutSig = ""; };
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) => Tick();
        timer.Start();
        Tick();
    }


    static string Sig() { return string.Join(";", Screen.AllScreens.Select(s => s.DeviceName + s.Bounds + s.WorkingArea)); }

    void Tick()
    {
        try
        {
            var sig = Sig();
            if (sig != layoutSig) { layoutSig = sig; Rebuild(); }
            var fg = GetForegroundWindow(); RECT fr; GetWindowRect(fg, out fr);
            var cb = new System.Text.StringBuilder(64); GetClassName(fg, cb, 64); var cls = cb.ToString();
            bool shell = cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd";
            foreach (var sc in Screen.AllScreens)
            {
                ScreenButton b; if (!buttons.TryGetValue(sc.DeviceName, out b)) continue;
                var bd = sc.Bounds;
                bool fullscreen = fg != IntPtr.Zero && !shell && fr.L <= bd.Left && fr.T <= bd.Top && fr.R >= bd.Right && fr.B >= bd.Bottom;
                if (fullscreen) { if (b.Visible) b.Hide(); }
                else { if (!b.Visible) b.Show(); b.KeepOnTop(); }
            }
        }
        catch { }
    }

    void Rebuild()
    {
        var names = new Dictionary<string, string>();
        try { foreach (var m in Ccd.List()) if (m.Gdi != null) names[m.Gdi.ToUpperInvariant()] = m.Name; } catch { }
        var live = Screen.AllScreens.ToDictionary(s => s.DeviceName);
        foreach (var k in buttons.Keys.Where(k => !live.ContainsKey(k)).ToList()) { buttons[k].Close(); buttons.Remove(k); }
        foreach (var sc in live.Values)
        {
            ScreenButton b;
            if (!buttons.TryGetValue(sc.DeviceName, out b)) { b = new ScreenButton(sc.DeviceName, open, Moved); buttons[sc.DeviceName] = b; }
            string n; b.MonitorName = names.TryGetValue(sc.DeviceName.ToUpperInvariant(), out n) ? n : sc.DeviceName;
            Place(b, sc);
            if (!b.Visible) b.Show();
            b.KeepOnTop();
        }
    }

    void Place(ScreenButton b, Screen sc)
    {
        Point off;
        if (saved.TryGetValue(b.MonitorName, out off)) { b.UserPlaced = true; b.Location = Clamp(new Point(sc.Bounds.X + off.X, sc.Bounds.Y + off.Y), b, sc); return; }
        b.UserPlaced = false;
        b.Location = DefaultSpot(b, sc);
    }

    static Point DefaultSpot(ScreenButton b, Screen sc)
    {
        Rectangle bd = sc.Bounds, wa = sc.WorkingArea;
        if (wa.Bottom < bd.Bottom) { int h = bd.Bottom - wa.Bottom; return new Point(bd.Left + 12, wa.Bottom + (h - b.Height) / 2); }
        if (wa.Top > bd.Top) { int h = wa.Top - bd.Top; return new Point(bd.Left + 12, bd.Top + (h - b.Height) / 2); }
        return new Point(wa.Left + 12, wa.Bottom - b.Height - 12);
    }

    static Point Clamp(Point p, ScreenButton b, Screen sc)
    {
        var bd = sc.Bounds;
        return new Point(Math.Max(bd.Left, Math.Min(p.X, bd.Right - b.Width)), Math.Max(bd.Top, Math.Min(p.Y, bd.Bottom - b.Height)));
    }

    void Moved(ScreenButton b)
    {
        var sc = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == b.ScreenName) ?? Screen.FromControl(b);
        if (!b.UserPlaced) { saved.Remove(b.MonitorName); b.Location = DefaultSpot(b, sc); }
        else { b.Location = Clamp(b.Location, b, sc); saved[b.MonitorName] = new Point(b.Left - sc.Bounds.X, b.Top - sc.Bounds.Y); }
        try { System.IO.File.WriteAllLines(posFile, saved.Select(kv => kv.Key + "|" + kv.Value.X + "|" + kv.Value.Y)); } catch { }
    }
}

class HotkeyWindow : NativeWindow
{
    readonly Action onHotkey;
    public HotkeyWindow(Action a) { onHotkey = a; CreateHandle(new CreateParams()); }
    protected override void WndProc(ref Message m) { if (m.Msg == 0x0312) onHotkey(); base.WndProc(ref m); }
}

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    const string ShowEventName = "MonitorSwitch_Show";

    public static Icon MakeIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Color.FromArgb(76, 194, 255))) { g.FillRectangle(b, 1, 6, 13, 10); g.FillRectangle(b, 18, 6, 13, 10); }
            using (var pen = new Pen(Color.White, 2)) { g.DrawRectangle(pen, 1, 6, 13, 10); g.DrawRectangle(pen, 18, 6, 13, 10); }
            using (var b = new SolidBrush(Color.White)) { g.FillRectangle(b, 6, 17, 3, 4); g.FillRectangle(b, 23, 17, 3, 4); g.FillRectangle(b, 3, 21, 26, 3); }
        }
        var h = bmp.GetHicon(); var icon = (Icon)Icon.FromHandle(h).Clone(); DestroyIcon(h); bmp.Dispose(); return icon;
    }

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        if (args.Length > 0 && args[0] != "--background") return Cli(args);

        bool fresh; var mutex = new Mutex(true, "MonitorSwitchTray", out fresh);
        if (!fresh)
        {
            // Already running: ask it to pop up on the screen under the mouse.
            Win.AllowSetForegroundWindow(-1);
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return 0;
        }

        var popup = new Popup();
        var _ = popup.Handle;
        Action show = () => popup.BeginInvoke((Action)(() => { if (popup.Visible) popup.Hide(); else popup.ShowOnCursorScreen(); }));

        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() => { while (true) { ev.WaitOne(); show(); } }) { IsBackground = true }.Start();

        var hk = new HotkeyWindow(show);
        Win.RegisterHotKey(hk.Handle, 1, 0x0002 | 0x0001 | 0x4000, (uint)Keys.M); // Ctrl+Alt+M

        var tray = new NotifyIcon { Icon = MakeIcon(), Text = "Monitors (Ctrl+Alt+M)", Visible = true };
        tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) show(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (s, e) => show());
        menu.Items.Add("All monitors on", null, (s, e) => { try { Ccd.Apply(Ccd.List()); } catch (Exception ex) { MessageBox.Show(ex.Message); } });
        menu.Items.Add("-");
        menu.Items.Add("Quit", null, (s, e) => { tray.Visible = false; Application.Exit(); });
        tray.ContextMenuStrip = menu;

        var screenButtons = new ScreenButtons(show);
        if (args.Length == 0) show(); // launched by hand / taskbar: open right away
        Application.Run();
        GC.KeepAlive(mutex); GC.KeepAlive(hk); GC.KeepAlive(screenButtons);
        return 0;
    }

    static int Cli(string[] args)
    {
        AttachConsole(-1);
        try
        {
            var mons = Ccd.List();
            switch (args[0])
            {
                case "--list":
                    foreach (var m in mons) Console.WriteLine("{0,-22} {1,-4} {2,-8} {3}", m.Name, m.Active ? "ON" : "off", m.Primary ? "(main)" : "", m.Gdi);
                    return 0;
                case "--all": Ccd.Apply(mons); return 0;
                case "--only":
                case "--set":
                {
                    var names = args[1].Split(',').Select(x => x.Trim()).ToList();
                    var pick = mons.Where(m => names.Any(n => m.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (pick.Count != names.Count) { Console.WriteLine("Unknown monitor name. Use --list."); return 2; }
                    Ccd.Apply(pick); return 0;
                }
                case "--primary":
                {
                    var m = mons.FirstOrDefault(x => x.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                    if (m == null) { Console.WriteLine("Unknown monitor name."); return 2; }
                    Ccd.SetPrimary(m.Key); return 0;
                }
                case "--settings":
                    Win.OpenDisplaySettingsOn(Screen.FromPoint(Cursor.Position)); return 0;
                case "--snapshot":
                {
                    var p = new Popup(); p.Reload(Screen.FromPoint(Cursor.Position)); p.CreateControl();
                    var bmp = new Bitmap(p.Width, p.Height); p.DrawToBitmap(bmp, new Rectangle(0, 0, p.Width, p.Height));
                    bmp.Save(args[1]); return 0;
                }
            }
            Console.WriteLine("Usage: --list | --only NAME | --set N1,N2 | --all | --primary NAME | --settings | --snapshot FILE");
            return 1;
        }
        catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
    }
}
