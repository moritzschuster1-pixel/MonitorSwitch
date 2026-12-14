// MonitorSwitch - turn monitors on/off and pick the main display from any screen.
// Open it: the button on every screen's taskbar, Win+Ctrl+M, the tray icon, or the Start menu.
// CLI: --list | --group NAME | --only NAME | --set NAME1,NAME2 | --all | --primary NAME | --orient NAME ORIENTATION | --settings | --snapshot FILE.png [layout|settings|quick] [light]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: System.Reflection.AssemblyTitle("Monitors (MonitorSwitch)")]
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.0.0")]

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
        public int Y, Width, Height;
        public int Orientation;   // 0 = landscape, 1 = portrait, 2 = landscape (flipped), 3 = portrait (flipped)
        public static readonly string[] OrientationNames = { "Landscape", "Portrait", "Landscape (flipped)", "Portrait (flipped)" };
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
                m.X = sm.posX; m.Y = sm.posY; m.Width = (int)sm.width; m.Height = (int)sm.height;
                m.Primary = sm.posX == 0 && sm.posY == 0;
            }
            // DISPLAYCONFIG_ROTATION: 1 = none, 2 = 90, 3 = 180, 4 = 270 (Windows calls 90 "Portrait")
            switch (p.target.rotation)
            {
                case 2: m.Orientation = 1; break;
                case 3: m.Orientation = 2; break;
                case 4: m.Orientation = 3; break;
                default: m.Orientation = 0; break;
            }
        }
        var list = result.Values.ToList();
        foreach (var m in list)
            if (m.Active && (m.Orientation % 2 == 1) != (m.Height > m.Width)) { int t = m.Width; m.Width = m.Height; m.Height = t; }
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
        Persist();
    }

    // Save the current active setup in Windows' display database, so Windows itself comes back to it
    // after sleep, reboot or a monitor reconnecting (and shows the sign-in screen on the chosen main display).
    public static void Persist()
    {
        try
        {
            Thread.Sleep(300);
            PATH[] act; MODE[] modes; Query(QDC_ONLY_ACTIVE, out act, out modes);
            SetDisplayConfig((uint)act.Length, act, (uint)modes.Length, modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE dm, IntPtr hwnd, uint flags, IntPtr param);

    // Rotate one active monitor. orientation: 0 landscape, 1 portrait, 2 landscape flipped, 3 portrait flipped.
    // Returns true if Windows says a restart is needed for the change to show (it is saved either way).
    public static bool SetOrientation(string gdiName, int orientation)
    {
        if (orientation < 0 || orientation > 3) throw new ArgumentOutOfRangeException("orientation");
        if (string.IsNullOrEmpty(gdiName)) throw new Exception("That monitor isn't on.");
        var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        if (!EnumDisplaySettings(gdiName, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm)) throw new Exception("Couldn't read that monitor's settings.");
        if (dm.dmDisplayOrientation == orientation) return false;
        bool wasTall = dm.dmDisplayOrientation % 2 == 1, willBeTall = orientation % 2 == 1;
        if (wasTall != willBeTall) { int t = dm.dmPelsWidth; dm.dmPelsWidth = dm.dmPelsHeight; dm.dmPelsHeight = t; }
        dm.dmDisplayOrientation = orientation;
        dm.dmFields = 0x80 /*DM_DISPLAYORIENTATION*/ | 0x80000 /*DM_PELSWIDTH*/ | 0x100000 /*DM_PELSHEIGHT*/;
        int r = ChangeDisplaySettingsEx(gdiName, ref dm, IntPtr.Zero, 0x1 /*CDS_UPDATEREGISTRY*/, IntPtr.Zero);
        if (r == 1 /*DISP_CHANGE_RESTART*/) return true;
        if (r != 0) throw new Exception("Windows refused that orientation (error " + r + ").");
        return false;
    }

    // Put back an earlier on/off + main-display setup. If that fails, turn every connected screen on
    // (extend) so the user is never left on a screen they can't see.
    public static void Restore(List<Monitor> before, string mainKey)
    {
        try
        {
            Apply(before); Thread.Sleep(1500);
            if (mainKey != null && before.Count > 1) SetPrimary(mainKey);
        }
        catch
        {
            try { SetDisplayConfig(0, null, 0, null, SDC_APPLY | 0x4 /*SDC_TOPOLOGY_EXTEND*/); } catch { }
        }
    }

    public static int DevModeSize() { return Marshal.SizeOf(typeof(DEVMODE)); }

    // Current mode of one active monitor: { width, height, refresh Hz, orientation }.
    public static int[] CurrentMode(string gdiName)
    {
        var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        if (string.IsNullOrEmpty(gdiName) || !EnumDisplaySettings(gdiName, -1, ref dm)) return null;
        return new[] { dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency, dm.dmDisplayOrientation };
    }

    // Every 32-bit, non-interlaced mode the monitor offers, as { width, height, Hz }, in the current orientation.
    public static List<int[]> Modes(string gdiName)
    {
        var list = new List<int[]>();
        var cur = CurrentMode(gdiName); if (cur == null) return list;
        bool tall = cur[1] > cur[0];
        var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        for (int i = 0; i < 2000 && EnumDisplaySettings(gdiName, i, ref dm); i++)
        {
            if (dm.dmBitsPerPel != 32 || (dm.dmDisplayFlags & 2) != 0) continue;
            int w = dm.dmPelsWidth, h = dm.dmPelsHeight, hz = dm.dmDisplayFrequency;
            if ((h > w) != tall) { int t = w; w = h; h = t; }
            if (!list.Any(x => x[0] == w && x[1] == h && x[2] == hz)) list.Add(new[] { w, h, hz });
            dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        }
        return list;
    }

    // Change resolution and/or refresh rate (hz 0 = leave it to Windows).
    public static void SetMode(string gdiName, int w, int h, int hz)
    {
        var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        if (!EnumDisplaySettings(gdiName, -1, ref dm)) throw new Exception("Couldn't read that monitor's settings.");
        dm.dmPelsWidth = w; dm.dmPelsHeight = h; dm.dmFields = 0x80000 | 0x100000;
        if (hz > 0) { dm.dmDisplayFrequency = hz; dm.dmFields |= 0x400000 /*DM_DISPLAYFREQUENCY*/; }
        if (ChangeDisplaySettingsEx(gdiName, ref dm, IntPtr.Zero, 0x2 /*CDS_TEST*/, IntPtr.Zero) != 0) throw new Exception("This screen doesn't accept that mode.");
        int r = ChangeDisplaySettingsEx(gdiName, ref dm, IntPtr.Zero, 0x1 /*CDS_UPDATEREGISTRY*/, IntPtr.Zero);
        if (r != 0 && r != 1) throw new Exception("Windows refused that mode (error " + r + ").");
    }

    // HDR. Windows 11 24H2+ has separate HDR info/set requests (15/16); older builds only the advanced-color ones (9/10).
    [StructLayout(LayoutKind.Sequential)] struct ADV_INFO { public HEADER header; public uint value; public uint colorEncoding; public uint bitsPerColorChannel; }
    [StructLayout(LayoutKind.Sequential)] struct ADV_INFO2 { public HEADER header; public uint value; public uint colorEncoding; public uint bitsPerColorChannel; public uint activeColorMode; }
    [StructLayout(LayoutKind.Sequential)] struct SET_STATE { public HEADER header; public uint value; }
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADV_INFO req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADV_INFO2 req);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref SET_STATE req);

    static HEADER Hdr<T>(int type, Monitor m) { return new HEADER { type = type, size = (uint)Marshal.SizeOf(typeof(T)), adapterId = m.Adapter, id = m.TargetId }; }

    // 0 = this screen can't do HDR, 1 = HDR off, 2 = HDR on.
    public static int HdrState(Monitor m)
    {
        var i2 = new ADV_INFO2 { header = Hdr<ADV_INFO2>(15, m) };
        if (DisplayConfigGetDeviceInfo(ref i2) == 0) return (i2.value & 0x10) == 0 ? 0 : (i2.value & 0x20) != 0 ? 2 : 1;
        var i1 = new ADV_INFO { header = Hdr<ADV_INFO>(9, m) };
        if (DisplayConfigGetDeviceInfo(ref i1) == 0) return (i1.value & 1) == 0 ? 0 : (i1.value & 2) != 0 ? 2 : 1;
        return 0;
    }

    public static void SetHdr(Monitor m, bool on)
    {
        var s = new SET_STATE { header = Hdr<SET_STATE>(16, m), value = on ? 1u : 0u };
        if (DisplayConfigSetDeviceInfo(ref s) == 0) return;
        s.header.type = 10;
        int r = DisplayConfigSetDeviceInfo(ref s);
        if (r != 0) throw new Exception("Windows refused to switch HDR (error " + r + ").");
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

// Dark / light colours, switched from Settings.
static class Theme
{
    public static bool Light;
    public static event Action Changed;
    public static void Set(bool light) { Light = light; var c = Changed; if (c != null) c(); }
    static Color P(int dark, int light) { return Light ? Color.FromArgb(light, light, light) : Color.FromArgb(dark, dark, dark); }
    public static Color Bg { get { return P(32, 243); } }
    public static Color Card { get { return P(45, 255); } }
    public static Color CardHover { get { return P(56, 232); } }
    public static Color TabHover { get { return P(38, 236); } }
    public static Color Sunken { get { return P(26, 228); } }
    public static Color Border { get { return P(70, 205); } }
    public static Color Line { get { return P(95, 190); } }
    public static Color Off { get { return P(85, 190); } }
    public static Color Knob { get { return P(210, 110); } }
    public static Color TextC { get { return Light ? Color.FromArgb(26, 26, 26) : Color.White; } }
    public static Color Dim { get { return P(165, 96); } }
    public static Color Accent { get { return Light ? Color.FromArgb(0, 103, 192) : Color.FromArgb(76, 194, 255); } }
    public static Color AccentHover { get { return Light ? Color.FromArgb(25, 125, 215) : Color.FromArgb(110, 208, 255); } }
    public static Color OnAccent { get { return Light ? Color.White : Color.Black; } }
    public static Color AccentSoft { get { return Color.FromArgb(Light ? 30 : 40, Accent); } }
    public static Color Warn { get { return Light ? Color.FromArgb(190, 70, 20) : Color.FromArgb(255, 160, 120); } }
}

// After a display change: either the 15-second "Keep these settings?" box (if switched on in Settings),
// or just remember the new setup.
static class Changes
{
    public static void Done(Action revert)
    {
        if (Prefs.Confirm) KeepDialog.Ask(revert, SaveQuiet);
        else SaveQuiet();
    }
    static void SaveQuiet() { try { Prefs.SaveCurrent(); } catch (Exception ex) { Log.Write(ex); } }
}

class Popup : Form
{
    static Color Bg { get { return Theme.Bg; } }
    static Color Card { get { return Theme.Card; } }
    static Color CardHover { get { return Theme.CardHover; } }
    static Color Accent { get { return Theme.Accent; } }
    static Color TextC { get { return Theme.TextC; } }
    static Color Dim { get { return Theme.Dim; } }
    static Color Off { get { return Theme.Off; } }
    const int W = 380, Pad = 16, RowH = 58;
    static readonly Font FTitle = new Font("Segoe UI Semibold", 13f), FName = new Font("Segoe UI Semibold", 10.5f),
        FSub = new Font("Segoe UI", 8.5f), FBtn = new Font("Segoe UI", 9.5f);

    List<Ccd.Monitor> mons = new List<Ccd.Monitor>();
    readonly HashSet<string> sel = new HashSet<string>();
    int tab;              // 0 = Monitors, 1 = Layout, 2 = Settings
    const int MapH = 150, OrientRowH = 70;
    string main;          // key of the monitor that should be the main display
    string here;          // key of the monitor the popup was opened on
    Screen screen;
    string status = "";
    readonly List<Hit> hits = new List<Hit>();
    Point mouse = new Point(-1, -1);

    class Hit { public Rectangle R; public Action Do; public Action RightDo; public string Id; }

    public Popup()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Bg; DoubleBuffered = true; Width = W; KeyPreview = true;
        Theme.Changed += () => { BackColor = Bg; Invalidate(); };
        Deactivate += (s, e) => Hide();
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); if (e.KeyCode == Keys.Enter) Commit(); };
        MouseMove += (s, e) => { mouse = e.Location; Invalidate(); };
        MouseLeave += (s, e) => { mouse = new Point(-1, -1); Invalidate(); };
        MouseClick += (s, e) =>
        {
            var h = hits.LastOrDefault(x => x.R.Contains(e.Location)); if (h == null) return;
            if (e.Button == MouseButtons.Right) { if (h.RightDo != null) h.RightDo(); }
            else h.Do();
        };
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
        ResizeForTab();
        Invalidate();
    }

    public void ShowLayoutTab() { tab = 1; ResizeForTab(); }
    public void ShowSettingsTab() { tab = 2; ResizeForTab(); }

    void ResizeForTab()
    {
        int header = Pad + 34 + 36 + 22;
        if (tab == 0) Height = header + mons.Count * (RowH + 8) + 8 + GroupRects().Item2 + 38 + 10 + 40 + 10 + 34 + 26 + Pad;
        else if (tab == 2) Height = header + SettingRows().Count * (RowH + 8) + 26 + Pad;
        else Height = header + MapH + 12 + mons.Count(m => m.Active) * (OrientRowH + 8) + 26 + Pad;
    }

    void SwitchTab(int t)
    {
        if (tab == t) return;
        tab = t; status = "";
        var bottom = Bottom; ResizeForTab();
        Top = Math.Max(screen != null ? screen.WorkingArea.Top + 8 : 0, bottom - Height);   // grow upward, stay on screen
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
        using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        int y = Pad;
        TextRenderer.DrawText(g, tab == 2 ? "Settings" : "Monitors", FTitle, new Point(Pad - 2, y), TextC);
        DrawBtn(g, new Rectangle(W - Pad - 28, y + 2, 28, 28), "✕", false, "close", () => Hide());
        DrawBtn(g, new Rectangle(W - Pad - 28 - 34, y + 2, 28, 28), "⚙", tab == 2, "settings-tab", () => SwitchTab(tab == 2 ? 0 : 2));
        y += 34;
        // tabs
        int tw = (W - Pad * 2) / 2;
        Tab(g, new Rectangle(Pad, y, tw, 30), "Monitors", tab == 0, () => SwitchTab(0));
        Tab(g, new Rectangle(Pad + tw, y, tw, 30), "Layout & orientation", tab == 1, () => SwitchTab(1));
        y += 36;
        if (tab == 1) { PaintLayout(g, y); return; }
        if (tab == 2) { PaintSettings(g, y); return; }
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
            using (var b = new SolidBrush(on ? Theme.OnAccent : Theme.Knob)) g.FillEllipse(b, on ? sw.Right - 18 : sw.X + 4, sw.Y + 4, 14, 14);

            // main-display pill (only for monitors that will be on)
            if (on)
            {
                bool isMain = main == mk;
                var pr = new Rectangle(sw.X - 74, r.Y + (RowH - 26) / 2, 64, 26);
                Pill(g, pr, isMain ? "★ Main" : "Set main", isMain, () => { if (main != mk) { main = mk; Commit(); } });
            }
            // arrow: quick settings for this screen (resolution, refresh rate, orientation, HDR)
            if (m.Active && m.Gdi != null)
            {
                var ar = new Rectangle(sw.X - 74 - 34, r.Y + (RowH - 26) / 2, 26, 26);
                var gdi = m.Gdi; var rowScreen = RectangleToScreen(r);
                Pill(g, ar, "▾", false, () => { Hide(); QuickMenu.Open(gdi, rowScreen); });
            }
            y += RowH + 8;
        }
        y += 8;

        // Groups: saved sets of monitors (+ main display). Click applies, right-click deletes.
        TextRenderer.DrawText(g, "Groups  ·  right-click a group to delete it", FSub, new Point(Pad, y), Dim);
        var gl = GroupRects();
        int gi = 0;
        foreach (var gr in Groups.All)
        {
            var rr = gl.Item1[gi++]; rr.Offset(0, y);
            var grp = gr; bool current = Groups.Matches(grp, mons);
            Pill(g, rr, grp.Name, current, () => ApplyGroup(grp));
            hits[hits.Count - 1].RightDo = () => DeleteGroup(grp);
        }
        var addR = gl.Item1[gi]; addR.Offset(0, y);
        Pill(g, addR, "+ Save as group", false, SaveGroup);
        y += gl.Item2;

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
            Hide(); var s = screen; new Thread(() => Win.OpenDisplaySettingsOn(s)) { IsBackground = true }.Start();
        });
        y += 34 + 6;
        TextRenderer.DrawText(g, status, FSub, new Rectangle(Pad, y, W - Pad * 2, 20), Theme.Warn, TextFormatFlags.EndEllipsis);
    }

    // Pill positions for the groups area (relative to its top) and the area's total height.
    Tuple<List<Rectangle>, int> GroupRects()
    {
        var list = new List<Rectangle>(); int x = Pad, y = 22, h = 28, maxW = W - Pad * 2;
        var names = Groups.All.Select(gr => gr.Name).Concat(new[] { "+ Save as group" });
        foreach (var n in names)
        {
            int w = Math.Min(maxW, TextRenderer.MeasureText(n, FSub).Width + 26);
            if (x + w > Pad + maxW) { x = Pad; y += h + 6; }
            list.Add(new Rectangle(x, y, w, h)); x += w + 6;
        }
        return Tuple.Create(list, y + h + 12);
    }

    void ApplyGroup(Groups.Group grp)
    {
        try { Hide(); Groups.Apply(grp); }
        catch (Exception ex) { status = ex.Message; Show(); Invalidate(); }
    }

    void DeleteGroup(Groups.Group grp)
    {
        Hide();
        if (MessageBox.Show("Delete the group \"" + grp.Name + "\"?", "Monitors", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
            Groups.Remove(grp.Name);
    }

    void SaveGroup()
    {
        // Saves what the switches show right now (applied or not) plus the main display.
        var on = mons.Where(m => sel.Contains(m.Key)).Select(m => m.Name).ToList();
        var mm = mons.FirstOrDefault(m => m.Key == main);
        string mainName = mm != null && sel.Contains(mm.Key) ? mm.Name : null;
        var scr = screen;
        Hide();
        string name = NameDialog.Ask("Save as group", string.Join(" + ", on) + (mainName != null && on.Count > 1 ? "  (main: " + mainName + ")" : ""), scr);
        if (string.IsNullOrWhiteSpace(name)) return;
        Groups.Save(name, on, mainName);
        ShowOnCursorScreen();
    }

    void Tab(Graphics g, Rectangle r, string text, bool active, Action a)
    {
        bool hov = r.Contains(mouse);
        if (active || hov) using (var b = new SolidBrush(active ? Card : Theme.TabHover)) g.FillRectangle(b, r);
        if (active) using (var b = new SolidBrush(Accent)) g.FillRectangle(b, r.X + 12, r.Bottom - 3, r.Width - 24, 3);
        TextRenderer.DrawText(g, text, FBtn, r, active ? TextC : Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        hits.Add(new Hit { R = r, Do = a, Id = "tab" });
    }

    void PaintLayout(Graphics g, int y)
    {
        TextRenderer.DrawText(g, "How Windows has your screens arranged (read live).", FSub, new Point(Pad, y), Dim);
        y += 22;
        var act = mons.Where(m => m.Active && m.Width > 0).ToList();
        var map = new Rectangle(Pad, y, W - Pad * 2, MapH);
        using (var path = Round(map, 8)) using (var b = new SolidBrush(Theme.Sunken)) g.FillPath(b, path);
        if (act.Count > 0)
        {
            int minX = act.Min(m => m.X), minY = act.Min(m => m.Y), maxX = act.Max(m => m.X + m.Width), maxY = act.Max(m => m.Y + m.Height);
            float sc = Math.Min((map.Width - 24f) / Math.Max(1, maxX - minX), (map.Height - 24f) / Math.Max(1, maxY - minY));
            float ox = map.X + (map.Width - (maxX - minX) * sc) / 2, oy = map.Y + (map.Height - (maxY - minY) * sc) / 2;
            foreach (var m in act)
            {
                var r = new Rectangle((int)(ox + (m.X - minX) * sc) + 2, (int)(oy + (m.Y - minY) * sc) + 2, (int)(m.Width * sc) - 4, (int)(m.Height * sc) - 4);
                bool isHere = m.Key == here;
                using (var b = new SolidBrush(isHere ? Theme.AccentSoft : Card)) g.FillRectangle(b, r);
                using (var pen = new Pen(m.Primary ? Accent : Theme.Line, m.Primary ? 2 : 1)) g.DrawRectangle(pen, r);
                var label = m.Name + "\n" + m.Width + "×" + m.Height + (m.Primary ? "\n★ main" : "");
                TextRenderer.DrawText(g, label, FSub, r, TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            }
        }
        y += MapH + 12;

        foreach (var m in act)
        {
            var r = new Rectangle(Pad, y, W - Pad * 2, OrientRowH);
            using (var path = Round(r, 8)) using (var b = new SolidBrush(Card)) g.FillPath(b, path);
            TextRenderer.DrawText(g, m.Name + (m.Key == here ? "  ·  this screen" : ""), FName, new Point(r.X + 12, r.Y + 6), TextC);
            int segW = (r.Width - 24) / 4;
            string[] shortNames = { "Landscape", "Portrait", "Land. flip", "Port. flip" };
            for (int o = 0; o < 4; o++)
            {
                var sr = new Rectangle(r.X + 12 + o * segW, r.Y + 32, segW - 4, 28);
                int oo = o; var mm = m;
                Pill(g, sr, shortNames[o], m.Orientation == o, () => SetOrientation(mm, oo));
            }
            y += OrientRowH + 8;
        }
        TextRenderer.DrawText(g, status, FSub, new Rectangle(Pad, y, W - Pad * 2, 20), Theme.Warn, TextFormatFlags.EndEllipsis);
    }

    class Setting { public string Name, Sub; public Func<bool> Get; public Action<bool> Set; }

    List<Setting> SettingRows()
    {
        return new List<Setting>
        {
            new Setting { Name = "Ask before keeping changes", Sub = "15-second undo box after every change",
                Get = () => Prefs.Confirm, Set = v => { Prefs.Confirm = v; Prefs.Save(); } },
            new Setting { Name = "Light mode", Sub = "Light colours for the panel and buttons",
                Get = () => Prefs.Light, Set = v => { Prefs.Light = v; Prefs.Save(); Theme.Set(v); } },
            new Setting { Name = "Restore my setup after sleep", Sub = "Puts your kept setup back after wake / sign-in",
                Get = () => Prefs.RestoreAfterSleep, Set = v => { Prefs.RestoreAfterSleep = v; Prefs.Save(); } },
            new Setting { Name = "Start with Windows", Sub = Installer.RunningInstalled ? "Starts as soon as you sign in" : "Only for the installed copy",
                Get = () => Prefs.Startup, Set = v => { Prefs.Startup = v; Prefs.Save(); if (Installer.RunningInstalled) Installer.SetStartup(v); } },
        };
    }

    void PaintSettings(Graphics g, int y)
    {
        TextRenderer.DrawText(g, "Monitors " + Installer.Version, FSub, new Point(Pad, y), Dim);
        y += 22;
        foreach (var st in SettingRows())
        {
            var r = new Rectangle(Pad, y, W - Pad * 2, RowH);
            bool on = st.Get(), hov = r.Contains(mouse);
            using (var path = Round(r, 8)) using (var b = new SolidBrush(hov ? CardHover : Card)) g.FillPath(b, path);
            TextRenderer.DrawText(g, st.Name, FName, new Point(r.X + 14, r.Y + 8), TextC);
            TextRenderer.DrawText(g, st.Sub, FSub, new Point(r.X + 14, r.Y + 32), Dim);
            var sw = new Rectangle(r.Right - 56, r.Y + (RowH - 22) / 2, 42, 22);
            using (var path = Round(sw, 11)) using (var b = new SolidBrush(on ? Accent : Off)) g.FillPath(b, path);
            using (var b = new SolidBrush(on ? Theme.OnAccent : Theme.Knob)) g.FillEllipse(b, on ? sw.Right - 18 : sw.X + 4, sw.Y + 4, 14, 14);
            var s = st;
            hits.Add(new Hit { R = r, Id = "setting", Do = () =>
            {
                try { s.Set(!s.Get()); status = ""; } catch (Exception ex) { status = ex.Message; }
                Invalidate();
            } });
            y += RowH + 8;
        }
        TextRenderer.DrawText(g, status, FSub, new Rectangle(Pad, y, W - Pad * 2, 20), Theme.Warn, TextFormatFlags.EndEllipsis);
    }

    void SetOrientation(Ccd.Monitor m, int orientation)
    {
        if (m.Orientation == orientation) return;
        int previous = m.Orientation; string gdi = m.Gdi;
        try
        {
            bool restartNeeded = Ccd.SetOrientation(gdi, orientation);
            Hide();
            Changes.Done(() => { try { Ccd.SetOrientation(gdi, previous); } catch { } });
            if (restartNeeded) MessageBox.Show("Windows will finish rotating this screen after a restart.", "Monitors");
        }
        catch (Exception ex) { status = ex.Message; Invalidate(); }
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
        var want = mons.Where(m => sel.Contains(m.Key)).ToList();
        var before = mons.Where(m => m.Active).ToList();
        var beforeMain = mons.FirstOrDefault(m => m.Primary);
        string beforeMainKey = beforeMain != null ? beforeMain.Key : null;
        bool topologyChanges = mons.Any(m => m.Active != sel.Contains(m.Key));
        bool mainChanges = main != null && want.Count > 1 && beforeMainKey != main;
        if (!topologyChanges && !mainChanges) { Hide(); return; }
        bool changed = false;
        try
        {
            if (topologyChanges) { changed = true; Ccd.Apply(want); Thread.Sleep(1500); }
            if (mainChanges) { changed = true; Ccd.SetPrimary(main); }
        }
        catch (Exception ex) { status = ex.Message; }
        // Even if a step failed half-way, something may have changed: always offer the 15 s revert.
        if (changed)
        {
            if (Prefs.Confirm) { Hide(); KeepDialog.Ask(() => Ccd.Restore(before, beforeMainKey), Prefs.SaveCurrent); }
            else { Changes.Done(null); if (status == "") Hide(); else Invalidate(); }
        }
        else Invalidate();
    }

    void DrawBtn(Graphics g, Rectangle r, string text, bool primary, string id, Action a)
    {
        bool hov = r.Contains(mouse);
        var c = primary ? (hov ? Theme.AccentHover : Accent) : (hov ? CardHover : Card);
        using (var path = Round(r, 6)) using (var b = new SolidBrush(c)) g.FillPath(b, path);
        TextRenderer.DrawText(g, text, FBtn, r, primary ? Theme.OnAccent : TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        hits.Add(new Hit { R = r, Do = a, Id = id });
    }

    void Pill(Graphics g, Rectangle r, string text, bool active, Action a)
    {
        bool hov = r.Contains(mouse);
        using (var path = Round(r, 13))
        {
            if (active) using (var b = new SolidBrush(Theme.AccentSoft)) g.FillPath(b, path);
            else if (hov) using (var b = new SolidBrush(CardHover)) g.FillPath(b, path);
            using (var pen = new Pen(active ? Accent : Theme.Line)) g.DrawPath(pen, path);
        }
        if (text == "▾")   // drawn chevron: the font glyph is tiny
        {
            int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            using (var pen = new Pen(TextC, 1.8f)) g.DrawLines(pen, new[] { new Point(cx - 5, cy - 2), new Point(cx, cy + 3), new Point(cx + 5, cy - 2) });
        }
        else TextRenderer.DrawText(g, text, FSub, r, active ? Accent : TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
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
    static Action revert, keep;
    readonly Label countdown;

    public static void Ask(Action revertAction) { Ask(revertAction, null); }

    public static void Ask(Action revertAction, Action keepAction)
    {
        CloseAll();
        revert = revertAction; keep = keepAction; secondsLeft = 15;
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
        open.Clear(); revert = null; keep = null;
    }

    KeepDialog()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Bg; Size = new Size(420, 150); Font = new Font("Segoe UI", 10f);
        var title = new Label { Text = "Keep these display settings?", ForeColor = Theme.TextC, Font = new Font("Segoe UI Semibold", 13f), Location = new Point(20, 16), AutoSize = true };
        countdown = new Label { ForeColor = Theme.Dim, Location = new Point(20, 50), Size = new Size(380, 22) };
        var keepBtn = new Button { Text = "Keep changes", Location = new Point(20, 92), Size = new Size(180, 38), FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Theme.OnAccent };
        var revertBtn = new Button { Text = "Revert", Location = new Point(220, 92), Size = new Size(180, 38), FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.TextC };
        keepBtn.FlatAppearance.BorderSize = 0; revertBtn.FlatAppearance.BorderSize = 0;
        keepBtn.Click += (s, e) => { var k = keep; CloseAll(); if (k != null) { try { k(); } catch { } } };
        // Don't let a stray Enter / key-repeat confirm on a screen you can't see: Keep needs a real click,
        // and only after the box has been up for a moment.
        keepBtn.TabStop = false; keepBtn.Enabled = false;
        var arm = new System.Windows.Forms.Timer { Interval = 1200 };
        arm.Tick += (s, e) => { arm.Stop(); arm.Dispose(); if (!keepBtn.IsDisposed) keepBtn.Enabled = true; };
        arm.Start();
        revertBtn.Click += (s, e) => { var r = revert; CloseAll(); if (r != null) r(); };
        Controls.Add(title); Controls.Add(countdown); Controls.Add(keepBtn); Controls.Add(revertBtn);
        ActiveControl = revertBtn;
        Paint += (s, e) => { using (var p = new Pen(Theme.Accent)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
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
    public static readonly Size BtnSize = new Size(62, 32);
    const int IconW = 44;    // left part opens the panel, right part (the arrow) opens this screen's quick settings
    readonly Action onClick; readonly Action<ScreenButton> onMoved, onArrow;
    Point down; bool pressed, dragging; int hover = -1;   // -1 none, 0 icon, 1 arrow
    public bool UserPlaced;

    public ScreenButton(string screenName, Action click, Action<ScreenButton> moved, Action<ScreenButton> arrow)
    {
        ScreenName = screenName; onClick = click; onMoved = moved; onArrow = arrow;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        Size = BtnSize; BackColor = Theme.Card; DoubleBuffered = true; Cursor = Cursors.Hand;
        MinimizeBox = false; MaximizeBox = false; ControlBox = false;
        using (var gp = RoundRect(new Rectangle(0, 0, Width, Height), 7)) Region = new Region(gp);
        var tip = new ToolTip(); tip.SetToolTip(this, "Monitors - click to switch, arrow for this screen's settings, drag to move");
        MouseMove += (s, e) => { int h = e.X >= IconW ? 1 : 0; if (h != hover) { hover = h; Invalidate(); } };
        MouseLeave += (s, e) => { hover = -1; Invalidate(); };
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
            if (dragging) { dragging = false; UserPlaced = true; onMoved(this); }
            else if (e.X >= IconW) onArrow(this);
            else onClick();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Monitors panel", null, (s, e) => onClick());
        menu.Items.Add("This screen's settings", null, (s, e) => onArrow(this));
        menu.Items.Add("Put button back in default spot", null, (s, e) => { UserPlaced = false; onMoved(this); });
        ContextMenuStrip = menu;
    }

    protected override CreateParams CreateParams
    { get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80 | 0x8; return cp; } }
    protected override bool ShowWithoutActivation { get { return true; } }

    public void KeepOnTop() { SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); }

    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    // Win+D / "minimize all" (also around sleep and sign-in) can minimize the button; put it back.
    public bool UnminimizeIfNeeded()
    {
        if (!IsHandleCreated || !IsIconic(Handle)) return false;
        ShowWindow(Handle, 4 /*SW_SHOWNOACTIVATE*/);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030;
        if (m.Msg == WM_SYSCOMMAND)
        {
            int cmd = m.WParam.ToInt32() & 0xFFF0;
            if (cmd == SC_MINIMIZE || cmd == SC_MAXIMIZE) return;
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, ClientRectangle);
        if (hover >= 0) using (var b = new SolidBrush(Theme.CardHover))
            g.FillRectangle(b, hover == 0 ? new Rectangle(0, 0, IconW, Height) : new Rectangle(IconW, 0, Width - IconW, Height));
        using (var pen = new Pen(Theme.Line)) using (var gp = RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), 7)) g.DrawPath(pen, gp);
        using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, IconW, 6, IconW, Height - 7);
        var fg = Theme.TextC;
        using (var b = new SolidBrush(Theme.Accent)) { g.FillRectangle(b, 9, 9, 11, 8); g.FillRectangle(b, 24, 9, 11, 8); }
        using (var pen = new Pen(fg, 1.5f)) { g.DrawRectangle(pen, 9, 9, 11, 8); g.DrawRectangle(pen, 24, 9, 11, 8); }
        using (var b = new SolidBrush(fg)) { g.FillRectangle(b, 13, 18, 3, 3); g.FillRectangle(b, 28, 18, 3, 3); g.FillRectangle(b, 9, 21, 26, 2); }
        // chevron pointing up (the quick menu opens above the taskbar)
        int cx = IconW + (Width - IconW) / 2, cy = Height / 2;
        using (var pen = new Pen(fg, 1.8f)) g.DrawLines(pen, new[] { new Point(cx - 4, cy + 2), new Point(cx, cy - 2), new Point(cx + 4, cy + 2) });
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
        string[] lines = new string[0];
        try { if (System.IO.File.Exists(posFile)) lines = System.IO.File.ReadAllLines(posFile); } catch { }
        foreach (var line in lines.Take(64))
        {
            // name|x|y  (split from the end so a '|' in a monitor name can't break it)
            int b = line.LastIndexOf('|'); if (b <= 0) continue;
            int a = line.LastIndexOf('|', b - 1); if (a <= 0) continue;
            int x, y;
            if (int.TryParse(line.Substring(a + 1, b - a - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out x) &&
                int.TryParse(line.Substring(b + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out y))
                saved[line.Substring(0, a)] = new Point(x, y);
        }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => { layoutSig = ""; };
        Theme.Changed += () => { foreach (var b in buttons.Values) b.Invalidate(); };
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) => Tick();
        timer.Start();
        Tick();
    }


    public void ForceRebuild() { layoutSig = ""; }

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
                else
                {
                    if (!b.Visible) b.Show();
                    if (b.UnminimizeIfNeeded() || b.Size != ScreenButton.BtnSize) { b.Size = ScreenButton.BtnSize; Place(b, sc); }
                    b.KeepOnTop();
                }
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
            if (!buttons.TryGetValue(sc.DeviceName, out b))
            {
                b = new ScreenButton(sc.DeviceName, open, Moved, x => QuickMenu.Toggle(x.ScreenName, x.Bounds));
                buttons[sc.DeviceName] = b;
            }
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

// The small menu that opens from a screen's arrow: orientation, resolution, refresh rate, HDR, main display, off.
class QuickMenu : Form
{
    static QuickMenu inst;
    public static Action OpenPanel;          // set by Program: opens the full panel
    string gdi; Rectangle anchor; string status = "";
    const int W = 350, Pad = 14;
    static readonly Font FTitle = new Font("Segoe UI Semibold", 12f), FSec = new Font("Segoe UI Semibold", 9f), FSub = new Font("Segoe UI", 8.5f), FBtn = new Font("Segoe UI", 9f);

    static QuickMenu Get() { if (inst == null || inst.IsDisposed) inst = new QuickMenu(); return inst; }

    // From a taskbar arrow: a second click on the same arrow closes it again.
    public static void Toggle(string gdiName, Rectangle anchorRect)
    {
        var q = Get();
        if (q.Visible && string.Equals(q.gdi, gdiName, StringComparison.OrdinalIgnoreCase)) { q.Hide(); return; }
        q.ShowFor(gdiName, anchorRect);
    }

    public static void Open(string gdiName, Rectangle anchorRect) { Get().ShowFor(gdiName, anchorRect); }

    public static Bitmap Snapshot(string gdiName)
    {
        var q = new QuickMenu(); q.gdi = gdiName; var h = q.Handle; q.Build();
        foreach (Control c in q.Controls) { var ch = c.Handle; }
        var bmp = new Bitmap(q.Width, q.Height); q.DrawToBitmap(bmp, new Rectangle(0, 0, q.Width, q.Height)); return bmp;
    }

    QuickMenu()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        Width = W; KeyPreview = true; DoubleBuffered = true; AutoScaleMode = AutoScaleMode.None;
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        Deactivate += (s, e) => { if (!busy) Hide(); };
        Paint += (s, e) => { using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
        Theme.Changed += () => { if (Visible) Build(); };
    }

    protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; cp.ExStyle |= 0x80; return cp; } }

    bool busy;   // true while a change is being applied (the display flicker can steal focus)

    void ShowFor(string gdiName, Rectangle anchorRect)
    {
        gdi = gdiName; anchor = anchorRect; status = "";
        Build(); Place();
        Show(); Activate(); Win.SetForegroundWindow(Handle);
    }

    void Place()
    {
        var sc = Screen.AllScreens.FirstOrDefault(s => s.DeviceName.Equals(gdi, StringComparison.OrdinalIgnoreCase)) ?? Screen.FromRectangle(anchor);
        var wa = sc.WorkingArea;
        int x = Math.Max(wa.Left + 8, Math.Min(anchor.Left, wa.Right - Width - 8));
        int y = anchor.Top - Height - 6;
        if (y < wa.Top + 8) y = anchor.Bottom + 6;
        y = Math.Max(wa.Top + 8, Math.Min(y, wa.Bottom - Height - 8));
        Location = new Point(x, y);
    }

    Label Text_(string text, Font f, Color c, int x, int y, int w)
    {
        var l = new Label { Text = text, Font = f, ForeColor = c, BackColor = Color.Transparent, Location = new Point(x, y), Size = new Size(w, f.Height + 4), AutoEllipsis = true, UseMnemonic = false };
        Controls.Add(l); return l;
    }

    Button Btn(string text, Rectangle r, bool active, Action a)
    {
        var b = new Button { Text = text, Bounds = r, FlatStyle = FlatStyle.Flat, Font = FBtn, TabStop = false, UseMnemonic = false, Padding = Padding.Empty,
            BackColor = active ? Theme.AccentSoft : Theme.Card, ForeColor = active ? Theme.Accent : Theme.TextC, Cursor = Cursors.Hand };
        if (active) b.BackColor = Blend(Theme.Card, Theme.Accent, Theme.Light ? 0.12 : 0.18);
        b.FlatAppearance.BorderColor = active ? Theme.Accent : Theme.Line;
        b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
        b.Click += (s, e) => a();
        Controls.Add(b); return b;
    }

    static Color Blend(Color a, Color b, double t)
    {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    ComboBox Combo(Rectangle r, List<string> items, int selected, Action<int> picked)
    {
        var c = new ComboBox { Location = r.Location, Width = r.Width, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Font = FBtn,
            BackColor = Theme.Card, ForeColor = Theme.TextC, MaxDropDownItems = 16, IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = r.Height - 6 };
        // Drawn by hand so the box and its list follow the dark / light theme.
        c.DrawItem += (s, e) =>
        {
            if (e.Index < 0) return;
            bool sel = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            using (var bg = new SolidBrush(sel ? Theme.Accent : Theme.Card)) e.Graphics.FillRectangle(bg, e.Bounds);
            TextRenderer.DrawText(e.Graphics, c.Items[e.Index].ToString(), FBtn, new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
                sel ? Theme.OnAccent : Theme.TextC, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        };
        c.Items.AddRange(items.Cast<object>().ToArray());
        if (selected >= 0 && selected < items.Count) c.SelectedIndex = selected;
        c.SelectionChangeCommitted += (s, e) => picked(c.SelectedIndex);
        Controls.Add(c); return c;
    }

    void Build()
    {
        SuspendLayout();
        foreach (var c in Controls.Cast<Control>().ToList()) c.Dispose();
        Controls.Clear();
        BackColor = Theme.Bg;
        int y = Pad, inner = W - Pad * 2;

        List<Ccd.Monitor> mons;
        try { mons = Ccd.List(); } catch (Exception ex) { mons = new List<Ccd.Monitor>(); status = ex.Message; }
        var m = mons.FirstOrDefault(x => x.Gdi != null && x.Gdi.Equals(gdi, StringComparison.OrdinalIgnoreCase));
        var cur = m != null ? Ccd.CurrentMode(m.Gdi) : null;
        if (m == null || cur == null)
        {
            Text_("This screen is off", FTitle, Theme.TextC, Pad, y, inner); y += 32;
            Btn("Open Monitors panel", new Rectangle(Pad, y, inner, 32), false, () => { Hide(); if (OpenPanel != null) OpenPanel(); }); y += 32 + Pad;
            Height = y; ResumeLayout(); Invalidate(); return;
        }
        int activeCount = mons.Count(x => x.Active);

        Text_(m.Name, FTitle, Theme.TextC, Pad, y, inner); y += 26;
        Text_((m.Primary ? "Main display  ·  " : "") + cur[0] + " × " + cur[1] + "  ·  " + cur[2] + " Hz", FSub, Theme.Dim, Pad, y, inner); y += 26;

        // Orientation
        Text_("Orientation", FSec, Theme.Dim, Pad, y, inner); y += 20;
        string[] on = { "Landscape", "Portrait", "Land. flip", "Port. flip" };
        int segW = (inner + 6) / 4;
        for (int o = 0; o < 4; o++)
        {
            int oo = o; int prev = m.Orientation; string g = m.Gdi;
            var ob = Btn(on[o], new Rectangle(Pad + o * segW, y, segW - 6, 30), m.Orientation == o, () =>
            {
                if (oo == prev) return;
                Apply(() => { if (Ccd.SetOrientation(g, oo)) MessageBox.Show("Windows will finish rotating this screen after a restart.", "Monitors"); },
                      () => { try { Ccd.SetOrientation(g, prev); } catch { } });
            });
            ob.Font = FSub;
        }
        y += 30 + 12;

        // Resolution + refresh rate
        var modes = Ccd.Modes(m.Gdi);
        var sizes = modes.Select(x => new { w = x[0], h = x[1] }).Distinct().OrderByDescending(x => x.w * x.h).ThenByDescending(x => x.w).ToList();
        var rates = modes.Where(x => x[0] == cur[0] && x[1] == cur[1]).Select(x => x[2]).Distinct().OrderByDescending(x => x).ToList();
        int half = (inner - 8) / 2;
        Text_("Resolution", FSec, Theme.Dim, Pad, y, half);
        Text_("Refresh rate", FSec, Theme.Dim, Pad + half + 8, y, half); y += 20;
        int ow = cur[0], oh = cur[1], ohz = cur[2]; string gd = m.Gdi;
        Combo(new Rectangle(Pad, y, half, 28), sizes.Select(x => x.w + " × " + x.h).ToList(), sizes.FindIndex(x => x.w == cur[0] && x.h == cur[1]), i =>
        {
            var pick = sizes[i]; if (pick.w == ow && pick.h == oh) return;
            var hzs = modes.Where(x => x[0] == pick.w && x[1] == pick.h).Select(x => x[2]).ToList();
            int hz = hzs.Contains(ohz) ? ohz : hzs.DefaultIfEmpty(0).Max();
            Apply(() => Ccd.SetMode(gd, pick.w, pick.h, hz), () => { try { Ccd.SetMode(gd, ow, oh, ohz); } catch { } });
        });
        Combo(new Rectangle(Pad + half + 8, y, half, 28), rates.Select(x => x + " Hz").ToList(), rates.IndexOf(cur[2]), i =>
        {
            int hz = rates[i]; if (hz == ohz) return;
            Apply(() => Ccd.SetMode(gd, ow, oh, hz), () => { try { Ccd.SetMode(gd, ow, oh, ohz); } catch { } });
        });
        y += 28 + 14;

        // HDR
        int hdr = Ccd.HdrState(m);
        Text_("HDR", FSec, Theme.Dim, Pad, y + 7, 60);
        if (hdr == 0) Text_("Not supported on this screen", FSub, Theme.Dim, Pad + 60, y + 7, inner - 60);
        else
        {
            var mm = m; bool isOn = hdr == 2;
            Btn(isOn ? "On" : "Off", new Rectangle(Pad + 60, y, 80, 30), isOn, () =>
                Apply(() => Ccd.SetHdr(mm, !isOn), () => { try { Ccd.SetHdr(mm, isOn); } catch { } }));
        }
        y += 30 + 14;

        // Main display / switch off / full panel
        int third = (inner - 12) / 3;
        if (!m.Primary && activeCount > 1)
        {
            var prevMain = mons.FirstOrDefault(x => x.Primary); string prevKey = prevMain != null ? prevMain.Key : null; string key = m.Key;
            Btn("Make main", new Rectangle(Pad, y, third, 30), false, () =>
                Apply(() => Ccd.SetPrimary(key), () => { if (prevKey != null) try { Ccd.SetPrimary(prevKey); } catch { } }));
        }
        else Btn("★ Main", new Rectangle(Pad, y, third, 30), true, () => { });
        if (activeCount > 1)
        {
            var before = mons.Where(x => x.Active).ToList(); var want = before.Where(x => x.Key != m.Key).ToList();
            var pm = mons.FirstOrDefault(x => x.Primary); string pk = pm != null ? pm.Key : null;
            Btn("Turn off", new Rectangle(Pad + third + 6, y, third, 30), false, () =>
            {
                Hide();
                try { Ccd.Apply(want); } catch (Exception ex) { MessageBox.Show(ex.Message, "Monitors"); return; }
                Changes.Done(() => Ccd.Restore(before, pk));
            });
        }
        Btn("All settings", new Rectangle(Pad + (third + 6) * 2, y, third, 30), false, () => { Hide(); if (OpenPanel != null) OpenPanel(); });
        y += 30 + 8;

        if (status != "") { Text_(status, FSub, Theme.Warn, Pad, y, inner); y += 20; }
        Height = y + Pad - 4;
        ResumeLayout(); Invalidate();
    }

    // Apply one change; with "Ask before keeping changes" on, show the undo box, otherwise stay open showing the new values.
    void Apply(Action change, Action revert)
    {
        busy = true;
        try { change(); status = ""; }
        catch (Exception ex) { status = ex.Message; busy = false; Build(); Place(); return; }
        if (Prefs.Confirm) { busy = false; Hide(); Changes.Done(revert); return; }
        Changes.Done(revert);
        var t = new System.Windows.Forms.Timer { Interval = 700 };   // let Windows finish the mode change, then show the new values
        t.Tick += (s, e) =>
        {
            t.Stop(); t.Dispose(); busy = false;
            if (!Visible) return;
            Build(); Place(); Activate();
        };
        t.Start();
    }
}

class HotkeyWindow : NativeWindow
{
    readonly Action onHotkey;
    public HotkeyWindow(Action a) { onHotkey = a; CreateHandle(new CreateParams()); }
    protected override void WndProc(ref Message m) { if (m.Msg == 0x0312 && m.WParam == (IntPtr)1) onHotkey(); base.WndProc(ref m); }
}

// One-click install / uninstall. Everything is per-user (no admin): %LOCALAPPDATA%\MonitorSwitch,
// Startup + Start menu shortcuts, and an entry in Settings > Apps (HKCU only).
static class Installer
{
    public const string Version = "1.3.0";
    const string AppName = "Monitors (MonitorSwitch)";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MonitorSwitch";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool DeleteFile(string path);

    public static string Dir
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root) || !System.IO.Path.IsPathRooted(root)) throw new Exception("Can't find your AppData\\Local folder.");
            return System.IO.Path.Combine(root, "MonitorSwitch");
        }
    }
    static readonly string[] OurFiles = { "MonitorSwitch.exe", "positions.txt", "MonitorSwitch.ico", "prefs.txt", "error.log", "groups.txt" };
    public static string Exe { get { return System.IO.Path.Combine(Dir, "MonitorSwitch.exe"); } }
    static string Self { get { return System.IO.Path.GetFullPath(Application.ExecutablePath); } }
    public static bool RunningInstalled { get { return string.Equals(Self, System.IO.Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase); } }

    static string StartupLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "MonitorSwitch.lnk"); } }
    static string MenuLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Monitors.lnk"); } }
    static string UninstallLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Uninstall Monitors.lnk"); } }
    static string DesktopLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Monitors.lnk"); } }

    // Double-clicked from Downloads etc.: ask, install, start.
    public static int Prompt()
    {
        bool update = System.IO.File.Exists(Exe);
        Version installed = null;
        try { if (update) installed = new Version(FileVersionInfo.GetVersionInfo(Exe).FileVersion); } catch { }
        var mine = typeof(Installer).Assembly.GetName().Version;
        string msg = installed != null && installed > mine
            ? "A newer version (" + installed + ") is already installed.\n\nReplace it with this older version " + Version + "?"
            : update
            ? "Update Monitors to version " + Version + "?"
            : "Install Monitors?\n\n" +
              "Adds a small button to every screen's taskbar for turning monitors on/off, picking the main display and rotating screens. " +
              "No admin rights needed. It installs to your AppData folder, adds itself to Startup and the Start menu, " +
              "and lists itself under Settings > Apps.\n\n" +
              "Uninstall any time from Settings > Apps, or 'Uninstall Monitors' in the Start menu.";
        if (MessageBox.Show(msg, "Monitors " + Version, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return 1;
        try { Install(); }
        catch (Exception ex) { MessageBox.Show("Install failed: " + ex.Message, "Monitors", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
        Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Dir });
        return 0;
    }

    public static void Install()
    {
        StopOthers();
        System.IO.Directory.CreateDirectory(Dir);
        if (!RunningInstalled)
        {
            System.IO.File.Copy(Self, Exe, true);
            // The user just chose to install this copy, so drop the downloaded-file marker on the installed copy
            // (otherwise Windows can show a security prompt every time it starts with Windows).
            DeleteFile(Exe + ":Zone.Identifier");
        }
        Prefs.Load();
        SetStartup(Prefs.Startup);
        Shortcut(MenuLnk, "", "Switch monitors on/off, pick the main display, rotate screens");
        Shortcut(UninstallLnk, "--uninstall", "Remove Monitors from this PC");
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", "MonitorSwitch");
            k.SetValue("DisplayIcon", Exe + ",0");
            k.SetValue("InstallLocation", Dir);
            k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
            k.SetValue("QuietUninstallString", "\"" + Exe + "\" --uninstall-quiet");
            k.SetValue("URLInfoAbout", "https://github.com/moritzschuster1-pixel/MonitorSwitch");
            k.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)Math.Max(1, new System.IO.FileInfo(Exe).Length / 1024), Microsoft.Win32.RegistryValueKind.DWord);
        }
    }

    public static int Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("Remove Monitors from this PC?\n\nYour monitors stay set up exactly as they are now.", "Monitors",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return 1;
        StopOthers();
        try { SetStartup(false); } catch { }
        foreach (var l in new[] { StartupLnk, MenuLnk, UninstallLnk }) TryDelete(l);
        if (ShortcutPointsHere(DesktopLnk)) TryDelete(DesktopLnk);
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

        string dir = Dir;
        // Only ever delete our own files, then the folder if (and only if) it's now empty.
        foreach (var f in OurFiles) if (!(RunningInstalled && f == "MonitorSwitch.exe")) TryDelete(System.IO.Path.Combine(dir, f));
        if (!quiet) MessageBox.Show("Monitors has been removed.", "Monitors", MessageBoxButtons.OK, MessageBoxIcon.Information);
        if (RunningInstalled)
        {
            // Our own exe is still running, so a hidden cmd removes it (and the then-empty folder) after we exit.
            // The path is built only from %LOCALAPPDATA%; refuse anything cmd could misread.
            if (dir.IndexOfAny(new[] { '"', '%', '^', '&', '|', '<', '>', '!' }) < 0)
            {
                string cmd = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
                Process.Start(new ProcessStartInfo(cmd, "/d /c ping -n 3 127.0.0.1 >nul & del /f /q \"" + Exe + "\" & rmdir \"" + dir + "\"")
                    { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory });
            }
        }
        else { try { System.IO.Directory.Delete(dir, false); } catch { } }
        return 0;
    }

    // Start at sign-in through a Task Scheduler task (runs right away; Startup-folder apps are held back by Windows
    // for 10-30 s). Per-user task, no admin needed. Falls back to the Startup-folder shortcut if the task can't be made.
    const string TaskName = "MonitorSwitch";
    public static void SetStartup(bool on)
    {
        if (!on)
        {
            Schtasks("/Delete /TN \"" + TaskName + "\" /F");
            TryDelete(StartupLnk);
            return;
        }
        string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        Func<string, string> esc = System.Security.SecurityElement.Escape;
        string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
            "<RegistrationInfo><Description>Starts Monitors (MonitorSwitch) when you sign in.</Description></RegistrationInfo>" +
            "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + esc(user) + "</UserId></LogonTrigger></Triggers>" +
            "<Principals><Principal id=\"Author\"><UserId>" + esc(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>" +
            "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
            "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>false</StartWhenAvailable>" +
            "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
            "<AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><Hidden>false</Hidden><RunOnlyIfIdle>false</RunOnlyIfIdle>" +
            "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority></Settings>" +
            "<Actions Context=\"Author\"><Exec><Command>" + esc(Exe) + "</Command><Arguments>--background</Arguments><WorkingDirectory>" + esc(Dir) + "</WorkingDirectory></Exec></Actions></Task>";
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MonitorSwitch-task-" + Guid.NewGuid().ToString("N") + ".xml");
        bool ok = false;
        try
        {
            System.IO.File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
            ok = Schtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F") == 0;
        }
        catch { }
        finally { TryDelete(tmp); }
        if (ok) TryDelete(StartupLnk);
        else Shortcut(StartupLnk, "--background", "Monitors");
    }

    static int Schtasks(string args)
    {
        var p = Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true });
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
        return p.ExitCode;
    }

    static void StopOthers()
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (var p in Process.GetProcessesByName("MonitorSwitch"))
        {
            try
            {
                if (p.Id == me) continue;
                string file = null; try { file = p.MainModule.FileName; } catch { }
                // Only stop our own installed copy; skip anything we can't positively identify.
                if (file == null || !string.Equals(System.IO.Path.GetFullPath(file), System.IO.Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase)) continue;
                p.Kill(); p.WaitForExit(3000);
            }
            catch { }
        }
    }

    static void TryDelete(string f) { try { if (System.IO.File.Exists(f)) System.IO.File.Delete(f); } catch { } }

    static object Shell() { return Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")); }

    static void Shortcut(string lnk, string args, string desc)
    {
        object sh = Shell();
        object sc = sh.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
        var t = sc.GetType(); var set = System.Reflection.BindingFlags.SetProperty;
        t.InvokeMember("TargetPath", set, null, sc, new object[] { Exe });
        t.InvokeMember("Arguments", set, null, sc, new object[] { args });
        t.InvokeMember("Description", set, null, sc, new object[] { desc });
        t.InvokeMember("WorkingDirectory", set, null, sc, new object[] { Dir });
        t.InvokeMember("IconLocation", set, null, sc, new object[] { Exe + ",0" });
        t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
        Marshal.FinalReleaseComObject(sc); Marshal.FinalReleaseComObject(sh);
    }

    static bool ShortcutPointsHere(string lnk)
    {
        if (!System.IO.File.Exists(lnk)) return false;
        try
        {
            object sh = Shell();
            object sc = sh.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            var target = (string)sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null);
            Marshal.FinalReleaseComObject(sc); Marshal.FinalReleaseComObject(sh);
            return string.Equals(System.IO.Path.GetFullPath(target), System.IO.Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

// Remembers the last setup you confirmed with "Keep changes", and puts it back if Windows changes it
// while the PC sleeps / is locked (Windows often reshuffles monitors on wake).
static class Prefs
{
    public static bool RestoreAfterSleep = true;
    public static bool Confirm = false;      // the 15-second "Keep these display settings?" box (off by default)
    public static bool Light = false;
    public static bool Startup = true;
    public static List<string> On = new List<string>();
    public static string Main;
    static string FilePath { get { return System.IO.Path.Combine(Installer.Dir, "prefs.txt"); } }

    public static void Load()
    {
        try
        {
            if (!System.IO.File.Exists(FilePath)) return;
            foreach (var line in System.IO.File.ReadAllLines(FilePath).Take(32))
            {
                int i = line.IndexOf('='); if (i <= 0) continue;
                string k = line.Substring(0, i), v = line.Substring(i + 1);
                if (k == "restore") RestoreAfterSleep = v != "0";
                else if (k == "confirm") Confirm = v == "1";
                else if (k == "theme") Light = v == "light";
                else if (k == "startup") Startup = v != "0";
                else if (k == "main") Main = v.Length > 0 ? v : null;
                else if (k == "on") On = v.Split('\t').Where(x => x.Length > 0).ToList();
            }
        }
        catch { }
    }

    public static void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Installer.Dir);
            System.IO.File.WriteAllLines(FilePath, new[] { "restore=" + (RestoreAfterSleep ? "1" : "0"), "confirm=" + (Confirm ? "1" : "0"),
                "theme=" + (Light ? "light" : "dark"), "startup=" + (Startup ? "1" : "0"), "main=" + (Main ?? ""), "on=" + string.Join("\t", On) });
        }
        catch { }
    }

    public static void SaveCurrent()
    {
        var l = Ccd.List();
        On = l.Where(m => m.Active).Select(m => m.Name).ToList();
        var p = l.FirstOrDefault(m => m.Primary); Main = p != null ? p.Name : null;
        Save();
    }

    // Returns true if it changed anything.
    public static bool ApplyIfDrifted()
    {
        if (!RestoreAfterSleep || On.Count == 0) return false;
        var l = Ccd.List();
        var want = l.Where(m => On.Contains(m.Name)).ToList();
        if (want.Count == 0) return false;                       // none of your monitors are connected: leave it alone
        bool sameSet = l.Where(m => m.Active).Select(m => m.Name).OrderBy(x => x).SequenceEqual(want.Select(m => m.Name).OrderBy(x => x));
        var pm = l.FirstOrDefault(m => m.Primary);
        bool mainOk = Main == null || !want.Any(m => m.Name == Main) || (pm != null && pm.Name == Main);
        if (sameSet && mainOk) return false;
        if (!sameSet) { Ccd.Apply(want); Thread.Sleep(1500); l = Ccd.List(); }
        var mm = l.FirstOrDefault(m => m.Name == Main && m.Active);
        if (mm != null && !mm.Primary && l.Count(m => m.Active) > 1) Ccd.SetPrimary(mm.Key);
        return true;
    }
}

// Custom monitor groups: named sets of monitors to have on, plus which one is main. Stored by monitor name in groups.txt.
static class Groups
{
    public class Group { public string Name, Main; public List<string> On = new List<string>(); }
    public static List<Group> All = new List<Group>();
    static string FilePath { get { return System.IO.Path.Combine(Installer.Dir, "groups.txt"); } }

    static string Clean(string s) { return (s ?? "").Replace("\t", " ").Replace("\r", " ").Replace("\n", " ").Trim(); }

    public static void Load()
    {
        All = new List<Group>();
        try
        {
            if (!System.IO.File.Exists(FilePath)) return;
            foreach (var line in System.IO.File.ReadAllLines(FilePath).Take(100))
            {
                var f = line.Split('\t'); if (f.Length < 3 || f[0].Length == 0) continue;
                All.Add(new Group { Name = f[0], Main = f[1].Length > 0 ? f[1] : null, On = f.Skip(2).Where(x => x.Length > 0).ToList() });
            }
        }
        catch { }
    }

    static void Write()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Installer.Dir);
            System.IO.File.WriteAllLines(FilePath, All.Select(gr => gr.Name + "\t" + (gr.Main ?? "") + "\t" + string.Join("\t", gr.On)));
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    public static void Save(string name, List<string> on, string main)
    {
        name = Clean(name); if (name.Length == 0 || on.Count == 0) return;
        All.RemoveAll(gr => gr.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        All.Add(new Group { Name = name, Main = main, On = on.Select(Clean).ToList() });
        Write();
    }

    public static void Remove(string name) { All.RemoveAll(gr => gr.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); Write(); }

    public static Group Find(string name) { return All.FirstOrDefault(gr => gr.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); }

    // True if this group is what's on right now.
    public static bool Matches(Group gr, List<Ccd.Monitor> mons)
    {
        var active = mons.Where(m => m.Active).Select(m => m.Name).OrderBy(x => x).ToList();
        if (!active.SequenceEqual(gr.On.OrderBy(x => x))) return false;
        var pm = mons.FirstOrDefault(m => m.Primary);
        return gr.Main == null || gr.On.Count < 2 || (pm != null && pm.Name == gr.Main);
    }

    public static void Apply(Group gr, bool confirm = true)
    {
        var mons = Ccd.List();
        var want = mons.Where(m => gr.On.Contains(m.Name)).ToList();
        if (want.Count == 0) throw new Exception("None of the monitors in \"" + gr.Name + "\" are connected.");
        var before = mons.Where(m => m.Active).ToList();
        var pm = mons.FirstOrDefault(m => m.Primary); string beforeMain = pm != null ? pm.Key : null;
        bool sameSet = before.Select(m => m.Key).OrderBy(x => x).SequenceEqual(want.Select(m => m.Key).OrderBy(x => x));
        if (!sameSet) { Ccd.Apply(want); Thread.Sleep(1500); }
        var mm = Ccd.List().FirstOrDefault(m => m.Name == gr.Main && m.Active);
        if (mm != null && !mm.Primary && want.Count > 1) Ccd.SetPrimary(mm.Key);
        if (confirm) Changes.Done(() => Ccd.Restore(before, beforeMain));
        else Prefs.SaveCurrent();
    }
}

// Small themed "type a name" box.
class NameDialog : Form
{
    public static string Ask(string title, string detail, Screen on)
    {
        using (var d = new NameDialog(title, detail))
        {
            var wa = (on ?? Screen.FromPoint(Cursor.Position)).WorkingArea;
            d.Location = new Point(wa.X + (wa.Width - d.Width) / 2, wa.Y + (wa.Height - d.Height) / 2);
            return d.ShowDialog() == DialogResult.OK ? d.box.Text.Trim() : null;
        }
    }

    readonly TextBox box;
    NameDialog(string title, string detail)
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Bg; Size = new Size(380, 176); Font = new Font("Segoe UI", 10f); KeyPreview = true;
        Controls.Add(new Label { Text = title, ForeColor = Theme.TextC, Font = new Font("Segoe UI Semibold", 13f), Location = new Point(18, 14), AutoSize = true });
        Controls.Add(new Label { Text = detail, ForeColor = Theme.Dim, Font = new Font("Segoe UI", 8.5f), Location = new Point(18, 46), Size = new Size(344, 18), AutoEllipsis = true, UseMnemonic = false });
        box = new TextBox { Location = new Point(18, 72), Width = 344, BackColor = Theme.Card, ForeColor = Theme.TextC, BorderStyle = BorderStyle.FixedSingle, MaxLength = 40 };
        Controls.Add(box);
        var ok = new Button { Text = "Save", Location = new Point(18, 120), Size = new Size(166, 36), FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Theme.OnAccent, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Location = new Point(196, 120), Size = new Size(166, 36), FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.TextC, DialogResult = DialogResult.Cancel };
        ok.FlatAppearance.BorderSize = 0; cancel.FlatAppearance.BorderSize = 0;
        Controls.Add(ok); Controls.Add(cancel);
        AcceptButton = ok; CancelButton = cancel;
        Paint += (s, e) => { using (var p = new Pen(Theme.Accent)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
        Shown += (s, e) => { Activate(); box.Focus(); };
    }
}

static class Log
{
    public static void Write(Exception ex)
    {
        try
        {
            string f = System.IO.Path.Combine(Installer.Dir, "error.log");
            if (System.IO.File.Exists(f) && new System.IO.FileInfo(f).Length > 200000) System.IO.File.Delete(f);
            System.IO.File.AppendAllText(f, DateTime.Now.ToString("s") + "  " + (ex != null ? ex.ToString() : "unknown error") + Environment.NewLine);
        }
        catch { }
    }
}

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool SetDefaultDllDirectories(uint flags);
    static string UserTag { get { try { return System.Security.Principal.WindowsIdentity.GetCurrent().User.Value; } catch { return Environment.UserName; } } }
    static string ShowEventName { get { return @"Local\MonitorSwitch_Show_" + UserTag; } }
    static string MutexName { get { return @"Local\MonitorSwitch_" + UserTag; } }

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
        // Load system DLLs only from System32, never from the folder the exe was downloaded to.
        try { SetDefaultDllDirectories(0x800 /*LOAD_LIBRARY_SEARCH_SYSTEM32*/); } catch { }
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        // Never die silently: log UI-thread errors and keep running; if a background thread crashes, restart.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => Log.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Log.Write(e.ExceptionObject as Exception);
            try { if (Installer.RunningInstalled) Process.Start(new ProcessStartInfo(Installer.Exe, "--background --restarted") { UseShellExecute = false }); } catch { }
        };
        if (args.Length > 0 && args[0] == "--install") { try { Installer.Install(); return 0; } catch { return 1; } }
        if (args.Length > 0 && args[0] == "--uninstall") return Installer.Uninstall(false);
        if (args.Length > 0 && args[0] == "--uninstall-quiet") return Installer.Uninstall(true);
        if (args.Length > 0 && args[0] != "--background") return Cli(args);
        // Double-clicked from anywhere but the install folder: offer to install.
        if (args.Length == 0 && !Installer.RunningInstalled) return Installer.Prompt();

        bool fresh; var mutex = new Mutex(true, MutexName, out fresh);
        if (!fresh && args.Contains("--restarted"))
        {
            // Restarting after a crash: wait for the old instance to finish dying.
            try { fresh = mutex.WaitOne(10000); } catch (AbandonedMutexException) { fresh = true; }
        }
        if (!fresh)
        {
            // Already running: ask it to pop up on the screen under the mouse.
            Win.AllowSetForegroundWindow(-1);
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return 0;
        }

        Prefs.Load(); Groups.Load();
        Theme.Light = Prefs.Light;
        var popup = new Popup();
        var _ = popup.Handle;
        Action show = () => popup.BeginInvoke((Action)(() => { if (popup.Visible) popup.Hide(); else popup.ShowOnCursorScreen(); }));

        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() => { while (true) { ev.WaitOne(); show(); } }) { IsBackground = true }.Start();

        var hk = new HotkeyWindow(show);
        // Win+Ctrl+M (Ctrl+Alt would clash with AltGr on many keyboard layouts). Fallback: Ctrl+Shift+Alt+M.
        string hotkey = "Win+Ctrl+M";
        if (!Win.RegisterHotKey(hk.Handle, 1, 0x0008 | 0x0002 | 0x4000, (uint)Keys.M))
        {
            hotkey = Win.RegisterHotKey(hk.Handle, 1, 0x0002 | 0x0004 | 0x0001 | 0x4000, (uint)Keys.M) ? "Ctrl+Shift+Alt+M" : null;
        }

        var tray = new NotifyIcon { Icon = MakeIcon(), Text = hotkey != null ? "Monitors (" + hotkey + ")" : "Monitors", Visible = true };
        tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) show(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (s, e) => show());
        menu.Items.Add("All monitors on", null, (s, e) =>
        {
            List<Ccd.Monitor> all; List<Ccd.Monitor> before; string beforeMain = null;
            try { all = Ccd.List(); before = all.Where(m => m.Active).ToList(); var pm = all.FirstOrDefault(m => m.Primary); if (pm != null) beforeMain = pm.Key; }
            catch (Exception ex) { MessageBox.Show(ex.Message); return; }
            if (all.All(m => m.Active)) return;
            try { Ccd.Apply(all); } catch (Exception ex) { MessageBox.Show(ex.Message); }
            Changes.Done(() => Ccd.Restore(before, beforeMain));
        });
        menu.Items.Add("Settings", null, (s, e) => popup.BeginInvoke((Action)(() => { popup.ShowSettingsTab(); popup.ShowOnCursorScreen(); })));
        QuickMenu.OpenPanel = show;
        var groupsItem = new ToolStripMenuItem("Groups");
        menu.Items.Insert(1, groupsItem);
        menu.Opening += (s, e) =>
        {
            groupsItem.DropDownItems.Clear();
            foreach (var gr in Groups.All)
            {
                var grp = gr;
                groupsItem.DropDownItems.Add(grp.Name, null, (s2, e2) => { try { Groups.Apply(grp); } catch (Exception ex) { MessageBox.Show(ex.Message, "Monitors"); } });
            }
            if (Groups.All.Count == 0) groupsItem.DropDownItems.Add(new ToolStripMenuItem("No groups yet - save one in the panel") { Enabled = false });
        };
        menu.Items.Add("-");
        menu.Items.Add("Quit", null, (s, e) => { tray.Visible = false; Application.Exit(); });
        tray.ContextMenuStrip = menu;

        var screenButtons = new ScreenButtons(show);

        // After sleep, unlock or sign-in: put your confirmed setup back if Windows changed it, and rebuild the buttons.
        Action restoreSoon = () =>
        {
            var t = new System.Windows.Forms.Timer { Interval = 4000 };
            t.Tick += (s, e) =>
            {
                t.Stop(); t.Dispose();
                try { Prefs.ApplyIfDrifted(); } catch (Exception ex) { Log.Write(ex); }
                screenButtons.ForceRebuild();
            };
            t.Start();
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Resume) popup.BeginInvoke(restoreSoon); };
        Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) =>
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock || e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLogon ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect)
                popup.BeginInvoke(restoreSoon);
        };
        if (args.Contains("--background")) restoreSoon();   // started with Windows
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
            int need = args[0] == "--orient" ? 3 : (args[0] == "--only" || args[0] == "--set" || args[0] == "--primary" || args[0] == "--snapshot" || args[0] == "--group") ? 2 : 1;
            if (args.Length < need) { Console.WriteLine("Missing argument. Run with --help for usage."); return 2; }
            var mons = Ccd.List();
            switch (args[0])
            {
                case "--list":
                    foreach (var m in mons)
                        Console.WriteLine("{0,-22} {1,-4} {2,-8} {3,-14} {4}", m.Name, m.Active ? "ON" : "off", m.Primary ? "(main)" : "",
                            m.Gdi, m.Active ? m.Width + "x" + m.Height + " at " + m.X + "," + m.Y + "  " + Ccd.Monitor.OrientationNames[m.Orientation] : "");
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
                case "--orient":
                {
                    var m = mons.FirstOrDefault(x => x.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                    if (m == null) { Console.WriteLine("Unknown monitor name."); return 2; }
                    int o = Array.FindIndex(new[] { "landscape", "portrait", "landscape-flipped", "portrait-flipped" }, n => n.Equals(args[2], StringComparison.OrdinalIgnoreCase));
                    if (o < 0) { Console.WriteLine("Orientation must be landscape, portrait, landscape-flipped or portrait-flipped."); return 2; }
                    Ccd.SetOrientation(m.Gdi, o); return 0;
                }
                case "--group":
                {
                    Groups.Load(); var gr = Groups.Find(args[1]);
                    if (gr == null) { Console.WriteLine("Unknown group. Groups: " + string.Join(", ", Groups.All.Select(x => x.Name))); return 2; }
                    Groups.Apply(gr, false); return 0;
                }
                case "--settings":
                    Win.OpenDisplaySettingsOn(Screen.FromPoint(Cursor.Position)); return 0;
                case "--snapshot":
                {
                    Prefs.Load(); Groups.Load(); Theme.Light = args.Contains("light") || Prefs.Light;
                    if (args.Length > 2 && args[2] == "quick")
                    {
                        var qb = QuickMenu.Snapshot(Screen.FromPoint(Cursor.Position).DeviceName); qb.Save(args[1]); return 0;
                    }
                    var p = new Popup(); p.Reload(Screen.FromPoint(Cursor.Position));
                    if (args.Length > 2 && args[2] == "layout") p.ShowLayoutTab();
                    if (args.Length > 2 && args[2] == "settings") p.ShowSettingsTab();
                    p.CreateControl();
                    var bmp = new Bitmap(p.Width, p.Height); p.DrawToBitmap(bmp, new Rectangle(0, 0, p.Width, p.Height));
                    bmp.Save(args[1]); return 0;
                }
            }
            Console.WriteLine("Usage: --list | --group NAME | --only NAME | --set N1,N2 | --all | --primary NAME | --orient NAME landscape|portrait|landscape-flipped|portrait-flipped | --settings | --snapshot FILE [layout|settings|quick] [light]");
            return 1;
        }
        catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
    }
}
