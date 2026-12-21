// MonitorSwitch - turn monitors on/off and pick the main display from any screen.
// Open it: the button on every screen's taskbar, Ctrl+Shift+Alt+M, the tray icon, or the Start menu.
// CLI: --list | --group NAME | --only NAME | --set NAME1,NAME2 | --all | --primary NAME | --orient NAME ORIENTATION | --settings | --snapshot FILE.png [settings|open|group] [light] [scale=1.5]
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
[assembly: System.Reflection.AssemblyVersion("1.6.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.6.0.0")]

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
        public bool Headset;      // a VR headset: you can't see Windows on it, so it never counts as "a screen that's on"
        public int Y, Width, Height;
        public int Orientation;   // 0 = landscape, 1 = portrait, 2 = landscape (flipped), 3 = portrait (flipped)
        public string Connection; // HDMI, DisplayPort, ... (the cable/port sets the highest refresh rate Windows offers)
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

    static string FriendlyName(LUID adapter, uint id, out bool headset)
    {
        var n = new TARGET_NAME();
        n.header.type = 2; n.header.size = (uint)Marshal.SizeOf(typeof(TARGET_NAME)); n.header.adapterId = adapter; n.header.id = id;
        bool ok = DisplayConfigGetDeviceInfo(ref n) == 0;
        string name = ok && !string.IsNullOrEmpty(n.friendlyName) ? n.friendlyName : "Display " + id;
        headset = LooksLikeHeadset(name, ok && (n.flags & 4) != 0 ? n.edidManufactureId : (ushort)0) || IsSpecialized(adapter, id);
        return name;
    }

    // VR headsets: known headset makers' EDID IDs, headset words in the name, or Windows marking the display as specialized.
    static readonly string[] HeadsetMakers = { "VLV", "HVR", "OVR", "PVR", "PXN", "BIG" };   // Valve, HTC, Oculus/Meta, Pimax (2), Bigscreen
    static bool LooksLikeHeadset(string name, ushort edidMaker)
    {
        if (edidMaker != 0)
        {
            int v = ((edidMaker & 0xFF) << 8) | (edidMaker >> 8);   // stored big-endian
            string id = new string(new[] { (char)('A' - 1 + ((v >> 10) & 31)), (char)('A' - 1 + ((v >> 5) & 31)), (char)('A' - 1 + (v & 31)) });
            if (HeadsetMakers.Contains(id)) return true;
        }
        return System.Text.RegularExpressions.Regex.IsMatch(name ?? "",
            @"\bVR\b|\bHMD\b|headset|vive|\brift\b|oculus|quest|reverb|pimax|varjo|valve index|mixed reality|bigscreen beyond",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)] struct SPECIALIZATION { public HEADER header; public uint value; }
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SPECIALIZATION req);
    static bool IsSpecialized(LUID adapter, uint id)
    {
        try
        {
            var q = new SPECIALIZATION();
            q.header.type = 12; q.header.size = (uint)Marshal.SizeOf(typeof(SPECIALIZATION)); q.header.adapterId = adapter; q.header.id = id;
            return DisplayConfigGetDeviceInfo(ref q) == 0 && (q.value & 1) != 0;   // isSpecializationEnabled
        }
        catch { return false; }
    }

    // The one safety rule, checked before every change of which screens are on: at least one real monitor stays on.
    // (If no real monitor is connected at all, there's nothing better to keep, so any non-empty set is allowed.)
    public static string WhyUnsafe(IEnumerable<Monitor> wanted, IEnumerable<Monitor> connected)
    {
        var w = wanted.ToList();
        if (w.Count == 0) return "At least one screen has to stay on.";
        if (!w.Any(m => !m.Headset) && connected.Any(m => !m.Headset))
            return "Keep at least one monitor on. A VR headset alone doesn't count: you couldn't see Windows on it.";
        return null;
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
            bool hs; string nm = FriendlyName(p.target.adapterId, p.target.id, out hs);
            result[TKey(p)] = new Monitor { Adapter = p.target.adapterId, TargetId = p.target.id, X = int.MaxValue, Name = nm, Headset = hs };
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
            m.Connection = ConnectionName(p.target.outputTechnology);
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
        string unsafeWhy = WhyUnsafe(want, List());
        if (unsafeWhy != null) throw new Exception(unsafeWhy);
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
        // "wanted" can hold a screen that has since been unplugged: check the rule again on what is really being switched on.
        unsafeWhy = WhyUnsafe(want.Where(m => chosen.Any(p => TKey(p) == m.Key)), List());
        if (unsafeWhy != null) throw new Exception("Those screens aren't connected any more.");
        var arr = chosen.Select(p => { p.flags = ACTIVE; p.source.modeInfoIdx = INVALID; p.target.modeInfoIdx = INVALID; return p; }).ToArray();
        var keys = arr.Select(TKey).ToList();
        int r = SetDisplayConfig((uint)arr.Length, arr, 0, null, SDC_APPLY | SDC_TOPOLOGY_SUPPLIED | SDC_ALLOW_PATH_ORDER_CHANGES);
        // Windows can answer "done" and still leave a screen off (seen 2026-12-21), so look at what is really on.
        if (r != 0 || !WaitFor(keys, 2500))
        {
            r = SetDisplayConfig((uint)arr.Length, arr, 0, null, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
            if (r != 0) throw new Exception("Windows refused that monitor setup (error " + r + ").");
            if (!WaitFor(keys, 3000)) throw new Exception("Windows didn't switch to those screens.");
            try { Layouts.Reapply(); } catch (Exception ex) { Log.Write(ex); }   // this way Windows puts them in any order
        }
        Persist();
    }

    static List<string> ActiveKeys() { PATH[] act; MODE[] modes; Query(QDC_ONLY_ACTIVE, out act, out modes); return act.Select(TKey).Distinct().OrderBy(x => x).ToList(); }

    // Waits until exactly these screens are on, twice in a row (a screen can blink off while it changes mode).
    public static bool WaitFor(IEnumerable<string> keys, int ms)
    {
        var want = keys.Distinct().OrderBy(x => x).ToList(); int seen = 0;
        for (var until = DateTime.UtcNow.AddMilliseconds(ms); ; Thread.Sleep(150))
        {
            bool same = false; try { same = ActiveKeys().SequenceEqual(want); } catch { }
            seen = same ? seen + 1 : 0;
            if (seen >= 2) return true;
            if (DateTime.UtcNow > until) return false;
        }
    }

    // The whole display setup as Windows has it: which screens, where, main, resolution, refresh rate, rotation.
    // Taken before every change, so any change can be put back exactly.
    public class Snapshot
    {
        PATH[] paths; MODE[] modes;
        public List<string> Keys;
        public static Snapshot Take()
        {
            var s = new Snapshot(); Query(QDC_ONLY_ACTIVE, out s.paths, out s.modes);
            s.Keys = s.paths.Select(TKey).Distinct().ToList(); return s;
        }
        // Returns false if the exact setup can't come back; then the same screens are on in a mode Windows picks, or else every
        // connected screen, so you are never left without a picture.
        public bool Restore()
        {
            if (SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES) == 0
                && WaitFor(Keys, 2500)) return true;
            if (!RestoreSafeMode()) AllOnNow();
            return false;
        }
        // The same screens, but Windows picks the mode: brings a screen back that can't show its old mode any more.
        public bool RestoreSafeMode()
        {
            var bare = paths.Select(p =>
            {
                p.flags = ACTIVE; p.source.modeInfoIdx = INVALID; p.target.modeInfoIdx = INVALID;
                p.target.refreshNum = 0; p.target.refreshDen = 0; p.target.scanLineOrdering = 0;   // the old refresh rate is kept here too
                return p;
            }).ToArray();
            return SetDisplayConfig((uint)bare.Length, bare, 0, null, SDC_APPLY | SDC_USE_SUPPLIED | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE) == 0 && WaitFor(Keys, 3000);
        }
    }

    // The last resort. Works even when no screen is on at all (Windows then refuses every question about displays with error 50).
    public static void AllOnNow() { SetDisplayConfig(0, null, 0, null, SDC_APPLY | 0x4 /*SDC_TOPOLOGY_EXTEND*/); }
    public static bool AnyOn() { try { return ActiveKeys().Count > 0; } catch { return false; } }

    // Makes a change that must not lose a screen. If one goes dark, puts everything back and says so.
    public static void Guard(Action change)
    {
        var before = Snapshot.Take();
        Exception error = null;
        try { change(); } catch (Exception ex) { error = ex; }   // a failed change can take a screen down too, so check either way
        if (WaitFor(before.Keys, 3000)) { if (error != null) throw error; return; }
        bool exact = before.Restore();
        throw new Exception(exact ? "A screen went dark during that change, so everything was put back."
                                  : "A screen went dark during that change. Your screens are back on, but check their settings.");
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

    static string ConnectionName(uint t)
    {
        switch (t)
        {
            case 0: return "VGA"; case 4: return "DVI"; case 5: return "HDMI"; case 10: return "DisplayPort"; case 11: return "DisplayPort";
            case 15: return "Wireless"; case 16: return "USB / dock"; case 0x80000000: return "built-in";
            default: return null;
        }
    }

    // Windows lists 59.94 Hz and friends as 59, 119, 143...; show them the way Windows Settings does.
    public static string HzLabel(int hz)
    {
        if (new[] { 23, 29, 47, 59, 71, 89, 119, 143, 239 }.Contains(hz))
            return ((hz + 1) / 1.001).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " Hz";
        return hz + " Hz";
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

    // The same for a monitor, with HDR paused meanwhile: with HDR on, some screens go dark when the refresh rate changes
    // although Windows accepted the mode (seen with an LG 27GL850 over HDMI: 100 to 60 or 75 Hz).
    // Returns something to tell the user, or null.
    public static string SetModeSafely(Monitor m, int w, int h, int hz)
    {
        bool hdr = HdrState(m) == 2;
        if (hdr) { Guard(() => SetHdr(m, false)); Thread.Sleep(300); }
        try { Guard(() => SetMode(m.Gdi, w, h, hz)); }
        catch { if (hdr) try { SetHdrSafely(m, true); } catch { } throw; }
        if (!hdr) return null;
        Thread.Sleep(300);
        try { SetHdrSafely(m, true); return null; }
        catch (Exception ex)
        {
            if (HdrState(m) == 1) return m.Name + " can't show HDR in this mode, so HDR is off now.";
            throw ex;
        }
    }

    // Switch HDR; if the screen goes dark with it, put it back. HDR can't be switched off on a dark screen, so first bring
    // the screen back in a mode Windows picks, then switch HDR off, then return to the old mode.
    public static void SetHdrSafely(Monitor m, bool on)
    {
        var before = Snapshot.Take(); bool was = HdrState(m) == 2;
        SetHdr(m, on);
        if (WaitFor(before.Keys, 2500)) return;
        if (!before.RestoreSafeMode()) AllOnNow();
        try { SetHdr(m, was); Thread.Sleep(300); } catch { }
        bool exact = before.Restore();
        throw new Exception(m.Name + " can't show HDR at this resolution and refresh rate, so " + (exact ? "it was put back." : "Windows picked another mode. Check that screen's settings."));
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

    // Put active monitors at these positions (by key). The one at 0,0 is the main display.
    public static void Arrange(Dictionary<string, Point> at)
    {
        PATH[] act; MODE[] modes; Query(QDC_ONLY_ACTIVE, out act, out modes);
        foreach (var p in act)
        {
            Point to; if (p.source.modeInfoIdx >= modes.Length || !at.TryGetValue(TKey(p), out to)) return;
            modes[p.source.modeInfoIdx].posX = to.X; modes[p.source.modeInfoIdx].posY = to.Y;
        }
        int r = SetDisplayConfig((uint)act.Length, act, (uint)modes.Length, modes, SDC_APPLY | SDC_USE_SUPPLIED | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES);
        if (r != 0) throw new Exception("Couldn't arrange the screens (error " + r + ").");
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
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);
    public static string ClassOf(IntPtr h) { var sb = new System.Text.StringBuilder(128); GetClassName(h, sb, 128); return sb.ToString(); }

    // The Settings window is titled in the user's language, so look for the frame that holds the SystemSettings process.
    static IntPtr FindSettings()
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("SystemSettings")) { pids.Add((uint)p.Id); p.Dispose(); }
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            if (ClassOf(h) != "ApplicationFrameWindow") return true;
            EnumChildWindows(h, (c, l2) => { uint pid; GetWindowThreadProcessId(c, out pid); if (pids.Contains(pid)) found = h; return found == IntPtr.Zero; }, IntPtr.Zero);
            return found == IntPtr.Zero;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : FindWindow("ApplicationFrameWindow", "Settings");
    }

    // Open Windows Settings > Display and move the window onto the given screen.
    public static void OpenDisplaySettingsOn(Screen target)
    {
        Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        var wa = target.WorkingArea;
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(150);
            IntPtr h = FindSettings();
            if (h == IntPtr.Zero) continue;
            if (IsZoomed(h)) ShowWindow(h, 9 /*restore*/);
            int w = Math.Min(1280, wa.Width - 40), ht = Math.Min(900, wa.Height - 40);
            SetWindowPos(h, IntPtr.Zero, wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - ht) / 2, w, ht, 0x0040 /*SHOWWINDOW*/);
            SetForegroundWindow(h);
            return;
        }
    }
}

// Display scaling (125%, 150%, ...). Everything is laid out in 96-dpi units and scaled by K.
static class Ui
{
    public static float K = 1f;
    public static void Init() { try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) K = Math.Max(1f, g.DpiX / 96f); } catch { } }
    public static int S(int v) { return (int)Math.Round(v * K); }
    public static Font F(string name, float points, float k) { return new Font(name, points * 96f / 72f * k, GraphicsUnit.Pixel); }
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

// The one panel. Page 0: arrangement map, a card per screen (click a card to open its settings in place), groups,
// quick actions. Page 1: settings. Page 2: group editor. Everything is drawn here in one style; choices open as themed menus.
// Two ways of working, picked in Settings: with an Apply button (changes are ticked first and applied together; the default)
// or instantly (every click applies at once).
class Popup : Form
{
    const int W = 400, Pad = 16, CardH = 60, RowH = 38, MapH = 100, CtlX = 132;
    // Layout below is in 96-dpi units; k is the scale on screen: Windows' display scaling, less if the panel would not fit the screen.
    float k;
    Font FTitle, FName, FSub, FBtn, FSec, FLabel, FIcon;
    void SetScale(float v)
    {
        if (k == v) return;
        k = v;
        FTitle = Ui.F("Segoe UI Semibold", 13f, k); FName = Ui.F("Segoe UI Semibold", 10.5f, k); FSub = Ui.F("Segoe UI", 8.5f, k);
        FBtn = Ui.F("Segoe UI", 9f, k); FSec = Ui.F("Segoe UI Semibold", 8f, k); FLabel = Ui.F("Segoe UI", 9.5f, k); FIcon = Ui.F("Segoe UI Symbol", 10f, k);
        nameBox.Font = Ui.F("Segoe UI", 11f, k);
    }
    int Px(int v) { return (int)Math.Round(v * k); }
    Rectangle Px(Rectangle r) { return Rectangle.FromLTRB(Px(r.Left), Px(r.Top), Px(r.Right), Px(r.Bottom)); }
    Point Units(Point p) { return new Point((int)(p.X / k), (int)(p.Y / k)); }
    // TextRenderer ignores the drawing scale, so text is placed in real pixels with fonts that are already scaled.
    void Txt(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags fl) { TextRenderer.DrawText(g, s, f, Px(r), c, fl); }
    void Txt(Graphics g, string s, Font f, Point p, Color c, TextFormatFlags fl = TextFormatFlags.Default) { TextRenderer.DrawText(g, s, f, new Point(Px(p.X), Px(p.Y)), c, fl); }
    int TextW(string s, Font f) { return (int)Math.Ceiling(TextRenderer.MeasureText(s, f).Width / k); }
    static int DetailsH { get { return 10 + 5 * RowH + 8; } }

    List<Ccd.Monitor> mons = new List<Ccd.Monitor>();
    int page;                 // 0 = screens, 1 = settings, 2 = group editor
    string expanded;          // key of the screen whose card is open
    string here;              // key of the screen the panel is on
    Screen screen;
    string status = "";
    bool busy, menuOpen, anchorTop;
    int anchorY;
    int[] curMode; List<int[]> modes = new List<int[]>(); int hdr;   // live details of the open card
    readonly List<Hit> hits = new List<Hit>();
    Point mouse = new Point(-1, -1);

    // Staged changes (Apply-button mode), by monitor key.
    readonly Dictionary<string, bool> pOn = new Dictionary<string, bool>();
    readonly Dictionary<string, int> pRot = new Dictionary<string, int>();
    readonly Dictionary<string, int[]> pMode = new Dictionary<string, int[]>();
    readonly Dictionary<string, bool> pHdr = new Dictionary<string, bool>();
    string pMain;
    string groupMain;   // main screen of the group that was picked: Windows may choose another one when screens come on

    // Group editor.
    readonly TextBox nameBox;
    string editOriginal;                                   // name of the group being edited, null for a new one
    List<string> editOn = new List<string>(); string editMain;
    Rectangle zoneOut, zoneIn;
    string dragName; Point dragStart; bool dragging;

    class Hit { public Rectangle R; public Action Do, RightDo; public string Drag; }

    static bool Staged { get { return Prefs.ApplyButton; } }

    public Popup()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Bg; DoubleBuffered = true; KeyPreview = true;
        nameBox = new TextBox { BorderStyle = BorderStyle.None, MaxLength = 40, Visible = false };
        SetScale(Ui.K); Width = Px(W);
        Controls.Add(nameBox);
        nameBox.GotFocus += (s, e) => Invalidate(); nameBox.LostFocus += (s, e) => Invalidate();
        Theme.Changed += () => { BackColor = Theme.Bg; StyleNameBox(); Invalidate(); };
        Deactivate += (s, e) => { if (!busy && !menuOpen) Hide(); };
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.Handled = true; if (page != 0) GoTo(0); else Hide(); }
            else if (e.KeyCode == Keys.Enter && page == 2) { e.Handled = true; e.SuppressKeyPress = true; SaveEditedGroup(); }
        };
        MouseDown += (s, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            var h = hits.LastOrDefault(x => x.Drag != null && x.R.Contains(Units(e.Location)));
            dragName = h != null ? h.Drag : null; dragStart = Units(e.Location); dragging = false;
        };
        MouseMove += (s, e) =>
        {
            mouse = Units(e.Location); if (e.Location != lastMouse) { lastMouse = e.Location; focus = -1; }
            if (dragName != null && !dragging && (Math.Abs(mouse.X - dragStart.X) > 5 || Math.Abs(mouse.Y - dragStart.Y) > 5)) dragging = true;
            Invalidate();
        };
        MouseUp += (s, e) =>
        {
            if (dragging)
            {
                if (zoneIn.Contains(Units(e.Location))) AddToGroup(dragName);
                else if (zoneOut.Contains(Units(e.Location))) RemoveFromGroup(dragName);
            }
            dragging = false; dragName = null; Invalidate();
        };
        MouseLeave += (s, e) => { mouse = new Point(-1, -1); Invalidate(); };
        MouseClick += (s, e) =>
        {
            if (dragging) return;   // WinForms raises the click before MouseUp; a drag is not a click
            var h = hits.LastOrDefault(x => x.R.Contains(Units(e.Location))); if (h == null) return;
            if (e.Button == MouseButtons.Right) { if (h.RightDo != null) h.RightDo(); }
            else if (h.Do != null) h.Do();
        };
    }

    protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; cp.ExStyle |= 0x80; return cp; } }

    // ---------- opening, sizing, placing ----------

    public bool ShowsScreen(string gdi)
    {
        var m = mons.FirstOrDefault(x => x.Key == expanded);
        return Visible && page == 0 && m != null && gdi != null && gdi.Equals(m.Gdi, StringComparison.OrdinalIgnoreCase);
    }

    // Open on the screen under the mouse. expandGdi: open that screen's card straight away (taskbar arrow).
    public void ShowOnCursorScreen(string expandGdi = null, int startPage = 0)
    {
        var cur = Cursor.Position; var s = Screen.FromPoint(cur);
        focus = -1; page = startPage; status = ""; expanded = null;
        Reload(s);
        if (expandGdi != null)
        {
            var m = mons.FirstOrDefault(x => x.Active && x.Gdi != null && x.Gdi.Equals(expandGdi, StringComparison.OrdinalIgnoreCase));
            if (m != null) { expanded = m.Key; LoadDetails(); Measure(); }
        }
        var wa = s.WorkingArea;
        anchorTop = cur.Y < wa.Top + wa.Height / 2;
        anchorY = anchorTop ? Math.Max(wa.Top + 8, cur.Y + 12) : Math.Min(cur.Y - 12, wa.Bottom - 8);
        Left = Math.Max(wa.Left + 8, Math.Min(cur.X - 30, wa.Right - Width - 8));
        Reposition();
        Show(); Activate(); Win.SetForegroundWindow(Handle);
    }

    void Reload(Screen on)
    {
        screen = on;
        try { mons = Ccd.List(); } catch (Exception ex) { mons = new List<Ccd.Monitor>(); status = ex.Message; }
        var h = mons.FirstOrDefault(m => m.Gdi != null && m.Gdi.Equals(on.DeviceName, StringComparison.OrdinalIgnoreCase)); here = h != null ? h.Key : null;
        if (expanded != null && !mons.Any(m => m.Key == expanded && m.Active)) expanded = null;
        TidyPending();
        LoadDetails();
        Measure();
        Invalidate();
    }

    void LoadDetails()
    {
        curMode = null; modes = new List<int[]>(); hdr = 0;
        var m = mons.FirstOrDefault(x => x.Key == expanded);
        if (m == null || m.Gdi == null) return;
        try { curMode = Ccd.CurrentMode(m.Gdi); modes = Ccd.Modes(m.Gdi); hdr = Ccd.HdrState(m); } catch { }
    }

    void Measure()
    {
        // Full size, or a little smaller if the page is taller than this screen (many screens, 150% scaling).
        int room = (screen ?? Screen.PrimaryScreen).WorkingArea.Height - 16;
        for (float s = Ui.K; ; s -= 0.05f)
        {
            SetScale(s);
            int need = Px(DoLayout(null));
            if (need > room && s > 0.6f) continue;
            Size = new Size(Px(W), need); break;
        }
        nameBox.Visible = page == 2;
    }

    // Keep the edge nearest the mouse where it was, so opening a card grows the panel away from the taskbar.
    void Reposition()
    {
        var wa = (Screen.AllScreens.FirstOrDefault(s => screen != null && s.DeviceName == screen.DeviceName) ?? Screen.FromControl(this)).WorkingArea;
        int top = anchorTop ? anchorY : anchorY - Height;
        Top = Math.Max(wa.Top + 8, Math.Min(top, wa.Bottom - Height - 8));
        Left = Math.Max(wa.Left + 8, Math.Min(Left, wa.Right - Width - 8));
    }

    void GoTo(int p) { focus = -1; page = p; status = ""; Measure(); Reposition(); Invalidate(); if (p == 2) { nameBox.Focus(); nameBox.SelectAll(); } else Focus(); }

    void Expand(string key)
    {
        expanded = expanded == key ? null : key;
        status = ""; LoadDetails(); Measure(); Reposition(); Invalidate();
    }

    void Relayout() { Measure(); Reposition(); Invalidate(); }

    // ---------- staged values ----------

    bool Want(Ccd.Monitor m) { bool v; return pOn.TryGetValue(m.Key, out v) ? v : m.Active; }
    string WantMain() { return pMain ?? MainKey(); }
    int WantRot(Ccd.Monitor m) { int v; return pRot.TryGetValue(m.Key, out v) ? v : m.Orientation; }
    int[] WantMode(Ccd.Monitor m) { int[] v; return pMode.TryGetValue(m.Key, out v) ? v : (m.Key == expanded ? curMode : null); }
    int WantHdr(Ccd.Monitor m) { bool v; return hdr == 0 ? 0 : pHdr.TryGetValue(m.Key, out v) ? (v ? 2 : 1) : hdr; }
    bool HasPending { get { return pOn.Count + pRot.Count + pMode.Count + pHdr.Count > 0 || pMain != null; } }

    void ClearPending() { pOn.Clear(); pRot.Clear(); pMode.Clear(); pHdr.Clear(); pMain = null; groupMain = null; }

    // Drop staged values that match what Windows has now (or that no longer make sense).
    void TidyPending()
    {
        foreach (var k in pOn.Keys.ToList()) { var m = mons.FirstOrDefault(x => x.Key == k); if (m == null || m.Active == pOn[k]) pOn.Remove(k); }
        foreach (var k in pRot.Keys.ToList()) { var m = mons.FirstOrDefault(x => x.Key == k); if (m == null || !m.Active || m.Orientation == pRot[k]) pRot.Remove(k); }
        foreach (var k in pMode.Keys.Concat(pHdr.Keys).ToList()) { var m = mons.FirstOrDefault(x => x.Key == k); if (m == null || !m.Active) { pMode.Remove(k); pHdr.Remove(k); } }
        if (pMain != null) { var m = mons.FirstOrDefault(x => x.Key == pMain); if (m == null || m.Primary || !Want(m)) pMain = null; }
    }

    // ---------- doing things ----------

    // Apply one change (or a set of them), then show the new state in place (or hand over to the 15 s box if that's on).
    // The setup before the change is kept whole, so "revert" brings back everything; undoHdr covers HDR, which isn't part of it.
    void Do(Action change, Action undoHdr = null)
    {
        Ccd.Snapshot was = null;
        try { was = Ccd.Snapshot.Take(); } catch (Exception ex) { status = ex.Message; Invalidate(); return; }
        Action revert = () => { was.Restore(); if (undoHdr != null) undoHdr(); };
        // Remember where the panel sits on its own monitor (by monitor, not by Windows' display number, which can change),
        // so it comes back to the same spot even when Windows moves that monitor in the desktop layout.
        string homeKey = here; Point rel = Point.Empty; int relAnchor = 0;
        if (screen != null) { rel = new Point(Left - screen.Bounds.X, Top - screen.Bounds.Y); relAnchor = anchorY - screen.Bounds.Y; }
        busy = true; status = ""; bool failed = false;
        try { change(); }
        catch (Exception ex) { status = ex.Message; failed = true; }
        if (failed)
        {
            if (!Ccd.AnyOn()) was.Restore();   // never leave the user without a picture
            // Part of it may have gone through. With the undo box on, go back; otherwise remember what is really on now.
            if (Prefs.Confirm) { try { revert(); } catch (Exception ex) { Log.Write(ex); } }
            else Changes.Done(null);
        }
        else
        {
            if (Prefs.Confirm) { busy = false; Hide(); Changes.Done(revert); return; }
            Changes.Done(revert);
        }
        var t = new System.Windows.Forms.Timer { Interval = 800 };   // let Windows finish the change first
        t.Tick += (s, e) =>
        {
            t.Stop(); t.Dispose();
            if (!Visible) { busy = false; return; }
            Screen same = null;
            try
            {
                var home = Ccd.List().FirstOrDefault(m => m.Key == homeKey && m.Active && m.Gdi != null);
                if (home != null) same = Screen.AllScreens.FirstOrDefault(x => x.DeviceName.Equals(home.Gdi, StringComparison.OrdinalIgnoreCase));
            }
            catch { }
            if (same == null) { busy = false; ShowOnCursorScreen(); return; }   // the panel's own screen was switched off
            string keep = status; Reload(same); status = keep;
            Left = same.Bounds.X + rel.X; anchorY = same.Bounds.Y + relAnchor;
            Relayout();
            Activate(); busy = false;
        };
        t.Start();
    }

    List<Ccd.Monitor> Active() { return mons.Where(m => m.Active).ToList(); }
    string MainKey() { var p = mons.FirstOrDefault(m => m.Primary); return p != null ? p.Key : null; }

    // Puts every staged change into effect: screens on/off, then rotation, resolution/refresh, HDR, then the main display.
    void ApplyPending()
    {
        if (!HasPending) return;
        var undo = new List<Action>();   // HDR
        var wantOn = mons.Where(Want).ToList();
        string why = Ccd.WhyUnsafe(wantOn, mons);
        if (why != null) { status = why; Relayout(); return; }
        var on = new Dictionary<string, bool>(pOn); var rot = new Dictionary<string, int>(pRot);
        var mode = new Dictionary<string, int[]>(pMode); var hd = new Dictionary<string, bool>(pHdr); string main = pMain ?? groupMain;
        ClearPending();
        Do(() =>
        {
            if (on.Count > 0) { Ccd.Apply(wantOn); Thread.Sleep(1500); }
            var now = Ccd.List();
            Func<string, Ccd.Monitor> live = k => now.FirstOrDefault(x => x.Key == k && x.Active && x.Gdi != null);
            foreach (var kv in rot)
            {
                var m = live(kv.Key); if (m == null) continue;
                int o = kv.Value;
                Ccd.Guard(() => { if (Ccd.SetOrientation(m.Gdi, o)) status = NeedsRestart; });
            }
            // HDR first when it is being switched off, last when it is being switched on: mode changes are safer without it.
            Action<bool> setHdr = on2 =>
            {
                foreach (var kv in hd.Where(x => x.Value == on2))
                {
                    var m = live(kv.Key); if (m == null) continue;
                    bool prev = Ccd.HdrState(m) == 2; bool v = kv.Value;
                    undo.Add(() => { try { Ccd.SetHdr(m, prev); } catch { } });
                    Ccd.SetHdrSafely(m, v);
                }
            };
            setHdr(false);
            foreach (var kv in mode)
            {
                var m = live(kv.Key); if (m == null) continue;
                string note = Ccd.SetModeSafely(m, kv.Value[0], kv.Value[1], kv.Value[2]); if (note != null) status = note;
            }
            setHdr(true);
            if (main != null && wantOn.Count > 1)
            {
                Thread.Sleep(300);
                var pm = Ccd.List().FirstOrDefault(x => x.Key == main && x.Active);
                if (pm != null && !pm.Primary) Ccd.Guard(() => Ccd.SetPrimary(pm.Key));
            }
        }, () =>
        {
            for (int i = undo.Count - 1; i >= 0; i--) undo[i]();
        });
    }

    void ToggleScreen(Ccd.Monitor m)
    {
        if (Staged)
        {
            bool v = !Want(m); groupMain = null;
            if (!v)
            {
                string why = Ccd.WhyUnsafe(mons.Where(x => x.Key != m.Key && Want(x)), mons);
                if (why != null) { status = why; Invalidate(); return; }
            }
            if (v == m.Active) pOn.Remove(m.Key); else pOn[m.Key] = v;
            if (!v && expanded == m.Key) expanded = null;
            if (!v && WantMain() == m.Key) pMain = null;
            status = ""; LoadDetails(); Relayout(); return;
        }
        var before = Active();
        var want = m.Active ? before.Where(x => x.Key != m.Key).ToList() : before.Concat(new[] { m }).ToList();
        string why2 = Ccd.WhyUnsafe(want, mons);
        if (why2 != null) { status = why2; Invalidate(); return; }
        if (m.Active && expanded == m.Key) expanded = null;
        Do(() => Ccd.Apply(want));
    }

    void SetOnly(Ccd.Monitor m)
    {
        if (m == null) { status = "Can't tell which screen this is."; Invalidate(); return; }
        string why = Ccd.WhyUnsafe(new[] { m }, mons);
        if (why != null) { status = why; Invalidate(); return; }
        if (Staged)
        {
            foreach (var x in mons) { if ((x.Key == m.Key) == x.Active) pOn.Remove(x.Key); else pOn[x.Key] = x.Key == m.Key; }
            groupMain = null; pMain = m.Primary ? null : m.Key; if (expanded != m.Key) expanded = null;
            status = ""; Relayout(); return;
        }
        var before = Active();
        if (before.Count == 1 && before[0].Key == m.Key) return;
        Do(() => Ccd.Apply(new[] { m }));
    }

    void AllOn()
    {
        if (Staged) { groupMain = null; foreach (var x in mons) { if (x.Active) pOn.Remove(x.Key); else pOn[x.Key] = true; } status = ""; Relayout(); return; }
        if (mons.All(m => m.Active)) return;
        Do(() => Ccd.Apply(mons));
    }

    void MakeMain(Ccd.Monitor m)
    {
        if (WantMain() == m.Key) { status = "To change the main display, switch it on for another screen."; Invalidate(); return; }
        if (Staged) { groupMain = null; pMain = m.Primary ? null : m.Key; status = ""; Invalidate(); return; }
        string key = m.Key;
        Do(() => Ccd.Guard(() => Ccd.SetPrimary(key)));
    }

    const string NeedsRestart = "Windows will finish rotating this screen after a restart.";

    void Rotate(Ccd.Monitor m, int o)
    {
        if (Staged) { if (o == m.Orientation) pRot.Remove(m.Key); else pRot[m.Key] = o; Invalidate(); return; }
        if (m.Orientation == o) return;
        string g = m.Gdi;
        Do(() => Ccd.Guard(() => { if (Ccd.SetOrientation(g, o)) status = NeedsRestart; }));
    }

    void SetMode(Ccd.Monitor m, int w, int h, int hz)
    {
        if (curMode == null) return;
        if (Staged)
        {
            if (w == curMode[0] && h == curMode[1] && hz == curMode[2]) pMode.Remove(m.Key); else pMode[m.Key] = new[] { w, h, hz };
            Invalidate(); return;
        }
        Do(() => { string note = Ccd.SetModeSafely(m, w, h, hz); if (note != null) status = note; });
    }

    void PickResolution(Ccd.Monitor m, Rectangle r)
    {
        var cm = WantMode(m); if (cm == null) return;
        var sizes = modes.Select(x => new Size(x[0], x[1])).Distinct().OrderByDescending(x => x.Width * x.Height).ThenByDescending(x => x.Width).ToList();
        ShowMenu(r, sizes.Select(x => x.Width + " × " + x.Height).ToList(), sizes.FindIndex(x => x.Width == cm[0] && x.Height == cm[1]), i =>
        {
            var pick = sizes[i]; if (pick.Width == cm[0] && pick.Height == cm[1]) return;
            var hzs = modes.Where(x => x[0] == pick.Width && x[1] == pick.Height).Select(x => x[2]).ToList();
            SetMode(m, pick.Width, pick.Height, hzs.Contains(cm[2]) ? cm[2] : hzs.DefaultIfEmpty(0).Max());
        });
    }

    void PickRefresh(Ccd.Monitor m, Rectangle r)
    {
        var cm = WantMode(m); if (cm == null) return;
        var rates = modes.Where(x => x[0] == cm[0] && x[1] == cm[1]).Select(x => x[2]).Distinct().OrderByDescending(x => x).ToList();
        ShowMenu(r, rates.Select(x => Ccd.HzLabel(x)).ToList(), rates.IndexOf(cm[2]), i => { if (rates[i] != cm[2]) SetMode(m, cm[0], cm[1], rates[i]); });
    }

    void ToggleHdr(Ccd.Monitor m)
    {
        bool want = WantHdr(m) != 2;
        if (Staged) { if (want == (hdr == 2)) pHdr.Remove(m.Key); else pHdr[m.Key] = want; Invalidate(); return; }
        var mm = m; bool was = hdr == 2;
        Do(() => Ccd.SetHdrSafely(mm, want), () => { try { Ccd.SetHdr(mm, was); } catch { } });
    }

    void UseGroup(Groups.Group grp)
    {
        if (Staged)
        {
            var want = mons.Where(m => grp.On.Contains(m.Name)).ToList();
            if (want.Count == 0) { status = "None of the screens in \"" + grp.Name + "\" are connected."; Invalidate(); return; }
            string why = Ccd.WhyUnsafe(want, mons);
            if (why != null) { status = why; Invalidate(); return; }
            foreach (var x in mons) { bool v = grp.On.Contains(x.Name); if (v == x.Active) pOn.Remove(x.Key); else pOn[x.Key] = v; }
            var mm = want.FirstOrDefault(x => x.Name == grp.Main);
            pMain = mm != null && !mm.Primary && want.Count > 1 ? mm.Key : null; groupMain = mm != null ? mm.Key : null;
            if (expanded != null && !want.Any(x => x.Key == expanded)) expanded = null;
            status = ""; LoadDetails(); Relayout(); return;
        }
        if (Groups.Matches(grp, mons)) return;
        Do(() => Groups.Apply(grp));
    }

    bool GroupIsWanted(Groups.Group grp)
    {
        var on = mons.Where(Want).Select(m => m.Name).OrderBy(x => x).ToList();
        if (!on.SequenceEqual(grp.On.OrderBy(x => x))) return false;
        var mm = mons.FirstOrDefault(m => m.Key == WantMain());
        return grp.Main == null || grp.On.Count < 2 || (mm != null && mm.Name == grp.Main);
    }

    void GroupMenu(Groups.Group grp)
    {
        ShowMenu(new Rectangle(mouse.X, mouse.Y, 1, 1), new List<string> { "Edit \"" + grp.Name + "\"", "Delete" }, -1, i =>
        {
            if (i == 0) EditGroup(grp);
            else { Groups.Remove(grp.Name); Relayout(); }
        });
    }

    // ---------- group editor ----------

    void EditGroup(Groups.Group grp)
    {
        editOriginal = grp != null ? grp.Name : null;
        if (grp != null) { editOn = grp.On.ToList(); editMain = grp.Main; nameBox.Text = grp.Name; }
        else
        {
            // a new group starts with the screens that are ticked on now
            editOn = mons.Where(Want).Select(m => m.Name).ToList();
            var mm = mons.FirstOrDefault(m => m.Key == WantMain()); editMain = mm != null && editOn.Contains(mm.Name) ? mm.Name : editOn.FirstOrDefault();
            nameBox.Text = "";
        }
        StyleNameBox();
        GoTo(2);
    }

    void StyleNameBox() { nameBox.BackColor = Theme.Sunken; nameBox.ForeColor = Theme.TextC; }

    void AddToGroup(string name)
    {
        if (name == null || editOn.Contains(name)) return;
        editOn.Add(name); if (editMain == null) editMain = name;
        status = ""; Relayout();
    }

    void RemoveFromGroup(string name)
    {
        if (name == null || !editOn.Remove(name)) return;
        if (editMain == name) editMain = editOn.FirstOrDefault();
        Relayout();
    }

    void SaveEditedGroup()
    {
        string name = nameBox.Text.Trim();
        if (name.Length == 0) { status = "Give the group a name."; Relayout(); nameBox.Focus(); return; }
        if (editOn.Count == 0) { status = "Drag at least one screen into the group."; Relayout(); return; }
        if (editOn.All(n => mons.Any(m => m.Name == n && m.Headset)))
        { status = "Add at least one monitor. A VR headset alone doesn't count: you couldn't see Windows on it."; Relayout(); return; }
        var clash = Groups.Find(name);
        if (clash != null && !clash.Name.Equals(editOriginal, StringComparison.OrdinalIgnoreCase))
        { status = "There is already a group called \"" + clash.Name + "\". Pick another name."; Relayout(); nameBox.Focus(); return; }
        Groups.Save(name, editOn, editOn.Count > 1 ? editMain : editOn[0], editOriginal);
        GoTo(0);
    }

    // ---------- menus ----------

    // A themed drop-down list under r (client coordinates).
    void ShowMenu(Rectangle r, List<string> items, int selected, Action<int> pick)
    {
        if (items.Count == 0) return;
        var cms = new ContextMenuStrip { Renderer = new ThemedRenderer(), ShowImageMargin = false, ShowCheckMargin = selected >= 0, Font = FLabel };
        for (int i = 0; i < items.Count; i++)
        {
            int ii = i;
            var it = new ToolStripMenuItem(items[i]) { Checked = i == selected, Padding = new Padding(4, 3, 4, 3) };
            it.Click += (s, e) => pick(ii);
            cms.Items.Add(it);
        }
        cms.MinimumSize = new Size(Math.Max(Px(r.Width), 10), 0);
        cms.Closed += (s, e) => BeginInvoke((Action)(() =>
        {
            menuOpen = false; cms.Dispose();
            if (!busy && Visible && Form.ActiveForm != this) Hide();
        }));
        menuOpen = true;
        cms.Show(this, new Point(Px(r.X), Px(r.Bottom + 2)));
    }

    bool Fits(string s, Rectangle r, TextFormatFlags fl)
    {
        int widest = s.Split(' ', '\n').Max(w => TextW(w, FSub));
        return widest <= r.Width && TextRenderer.MeasureText(s, FSub, new Size(Px(r.Width), 0), fl).Height <= Px(r.Height);
    }

    // ---------- keyboard ----------

    // Tab / Shift+Tab move through everything you can click, Enter or Space clicks it, the menu key or Shift+F10 right-clicks it.
    int focus = -1; Point lastMouse;
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key == Keys.Tab || key == (Keys.Tab | Keys.Shift))
        {
            var order = hits.Select((h, i) => i).Where(i => !hits.Take(i).Any(o => o.R == hits[i].R)).ToList(); if (order.Count == 0) return true;
            int at = order.IndexOf(focus);
            at = key == Keys.Tab ? at + 1 : (at < 0 ? order.Count : at) - 1;
            if (page == 2 && (at < 0 || at >= order.Count)) { focus = -1; nameBox.Focus(); } // the name box is part of the round
            else { focus = order[(at + order.Count) % order.Count]; if (nameBox.Focused) ActiveControl = null; }
            Invalidate(); return true;
        }
        if (focus >= 0 && focus < hits.Count && !nameBox.Focused)
        {
            var h = hits[focus];
            if (key == Keys.Enter || key == Keys.Space) { mouse = new Point(h.R.X + 4, h.R.Bottom - 2); if (h.Do != null) h.Do(); return true; }
            if ((key == Keys.Apps || key == (Keys.F10 | Keys.Shift)) && h.RightDo != null) { mouse = new Point(h.R.X + 4, h.R.Bottom - 2); h.RightDo(); return true; }
        }
        return base.ProcessCmdKey(ref msg, key);
    }

    // ---------- drawing ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(k, k);
        int need = Px(DoLayout(g));
        if (focus >= 0 && focus < hits.Count) using (var gp = Round(Rectangle.Inflate(hits[focus].R, 1, 1), 6)) using (var pen = new Pen(Theme.TextC, 2f)) g.DrawPath(pen, gp);
        g.ResetTransform();
        using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        // The window always fits what it shows: whatever changed (a message, a card, a page), fix the size right after this paint.
        if (need != Height && !resizePending)
        {
            resizePending = true;
            BeginInvoke((Action)(() => { resizePending = false; Relayout(); }));
        }
    }
    bool resizePending;

    // Lays out the page; draws it when g is given. Returns the height it needs.
    int DoLayout(Graphics g)
    {
        hits.Clear();
        int y = Pad;
        if (page == 1) return LayoutSettings(g, y);
        if (page == 2) return LayoutGroupEditor(g, y);

        y = Header(g, y, "Monitors", false);

        // arrangement map (what Windows has now)
        var act = mons.Where(m => m.Active && m.Width > 0).ToList();
        var map = new Rectangle(Pad, y, W - Pad * 2, MapH);
        Fill(g, map, Theme.Sunken, 8);
        if (act.Count > 0)
        {
            int minX = act.Min(m => m.X), minY = act.Min(m => m.Y), maxX = act.Max(m => m.X + m.Width), maxY = act.Max(m => m.Y + m.Height);
            float sc = Math.Min((map.Width - 24f) / Math.Max(1, maxX - minX), (map.Height - 20f) / Math.Max(1, maxY - minY));
            float ox = map.X + (map.Width - (maxX - minX) * sc) / 2, oy = map.Y + (map.Height - (maxY - minY) * sc) / 2;
            foreach (var m in act)
            {
                var r = new Rectangle((int)(ox + (m.X - minX) * sc) + 3, (int)(oy + (m.Y - minY) * sc) + 3, (int)(m.Width * sc) - 6, (int)(m.Height * sc) - 6);
                bool open = m.Key == expanded, hov = r.Contains(mouse);
                if (g != null)
                {
                    Fill(g, r, open ? Theme.AccentSoft : hov ? Theme.CardHover : Theme.Card, 4);
                    using (var gp = Round(r, 4)) using (var pen = new Pen(open || m.Primary ? Theme.Accent : Theme.Line, m.Primary ? 2f : 1f)) g.DrawPath(pen, gp);
                    // what fits in the box: name and "(this screen)", only the name, or only its marks; the card below has it all
                    string star = m.Primary ? "★ " : "", full = star + m.Name + (m.Key == here ? "\n(this screen)" : "");
                    var fl = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
                    string label = new[] { full, star + m.Name }.FirstOrDefault(s => Fits(s, r, fl)) ?? (m.Primary ? "★" : m.Key == here ? "●" : "");
                    Txt(g, label, FSub, r, Theme.TextC, fl);
                }
                var mk = m.Key;
                hits.Add(new Hit { R = r, Do = () => Expand(mk) });
            }
        }
        y += MapH + 18;

        // screens
        Section(g, Staged ? "SCREENS  ·  tick what you want, then Apply" : "SCREENS", y); y += 22;
        foreach (var m in mons) y = Card(g, m, y) + 8;
        y += 8;

        // groups
        Section(g, "GROUPS", y);
        if (g != null && Groups.All.Count > 0)
            Txt(g, "right-click to edit or delete", FSub, new Rectangle(Pad, y - 1, W - Pad * 2, 16), Theme.Dim, TextFormatFlags.Right);
        y += 22;
        if (Groups.All.Count == 0)
        {
            if (g != null) Txt(g, "Make named groups of screens, like \"Gaming\" or \"Work\", and switch between them in one click.",
                FSub, new Rectangle(Pad, y, W - Pad * 2, 34), Theme.Dim, TextFormatFlags.WordBreak);
            y += 38;
        }
        {
            int x = Pad, rowY = y, h = 30, maxR = W - Pad;
            var names = Groups.All.Select(gr => gr.Name).ToList();
            for (int i = 0; i <= names.Count; i++)
            {
                bool isNew = i == names.Count;
                string text = isNew ? "+ New group" : names[i];
                int w = Math.Min(W - Pad * 2, TextW(text, FBtn) + 28);
                if (x + w > maxR) { x = Pad; rowY += h + 8; }
                var r = new Rectangle(x, rowY, w, h);
                if (isNew) Chip(g, r, text, false, () => EditGroup(null), true);
                else
                {
                    var grp = Groups.All[i];
                    Chip(g, r, text, GroupIsWanted(grp), () => UseGroup(grp), false);
                    hits[hits.Count - 1].RightDo = () => GroupMenu(grp);
                }
                x += w + 8;
            }
            y = rowY + h + 10;
        }

        // footer
        y += 4;
        if (g != null) using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, Pad, y, W - Pad, y);
        y += 12;
        int third = (W - Pad * 2 - 16) / 3;
        var hereMon = mons.FirstOrDefault(m => m.Key == here);
        Button(g, new Rectangle(Pad, y, third, 34), "All on", false, AllOn);
        Button(g, new Rectangle(Pad + third + 8, y, third, 34), "Only this screen", false, () => SetOnly(hereMon));
        Button(g, new Rectangle(Pad + (third + 8) * 2, y, third, 34), "Windows settings", false, () =>
        {
            Hide(); var s = screen; new Thread(() => Win.OpenDisplaySettingsOn(s)) { IsBackground = true }.Start();
        });
        y += 34;
        if (Staged)
        {
            y += 8;
            int half = (W - Pad * 2 - 8) / 2;
            bool any = HasPending;
            Button(g, new Rectangle(Pad, y, half, 38), "Reset", false, () => { ClearPending(); status = ""; LoadDetails(); Relayout(); }, !any);
            Button(g, new Rectangle(Pad + half + 8, y, half, 38), "Apply", true, ApplyPending, !any);
            y += 38;
        }
        y = Status(g, y);
        return y + Pad;
    }

    int Card(Graphics g, Ccd.Monitor m, int y)
    {
        bool want = Want(m);
        bool open = m.Key == expanded && m.Active && want;
        var r = new Rectangle(Pad, y, W - Pad * 2, CardH + (open ? DetailsH : 0));
        var head = new Rectangle(r.X, r.Y, r.Width, CardH);
        bool hov = head.Contains(mouse) && m.Active;
        Fill(g, r, hov && !open ? Theme.CardHover : Theme.Card, 8);
        if (g != null && open) using (var gp = Round(r, 8)) using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, gp);
        if (g != null && want) using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, r.X, y + 16, 3, CardH - 32);

        var sub = new List<string>();
        bool changed = pOn.ContainsKey(m.Key);
        if (changed) sub.Add(want ? "turns on when you apply" : "turns off when you apply");
        else if (!m.Active) sub.Add("Off");
        else
        {
            sub.Add(m.Width + " × " + m.Height);
            if (m.Connection != null) sub.Add(m.Connection);
            if (m.Headset) sub.Add("VR headset");
            if (WantMain() == m.Key) sub.Add("main");
            if (m.Key == here) sub.Add("this screen");
        }
        if (g != null)
        {
            int tw = r.Width - 16 - (16 + 42 + 12 + 28 + 4);   // up to the arrow
            Txt(g, m.Name, FName, new Rectangle(r.X + 16, y + 10, tw, 22), want ? Theme.TextC : Theme.Dim, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            Txt(g, string.Join("  ·  ", sub), FSub, new Rectangle(r.X + 16, y + 34, tw, 18), changed ? Theme.Accent : Theme.Dim, TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
        var mk = m.Key; var mm = m;
        bool canOpen = m.Active && want;
        if (canOpen) hits.Add(new Hit { R = head, Do = () => Expand(mk) });

        var sw = new Rectangle(r.Right - 16 - 42, y + (CardH - 22) / 2, 42, 22);
        Switch(g, sw, want, () => ToggleScreen(mm));
        if (canOpen)
        {
            var cr = new Rectangle(sw.X - 12 - 28, y + (CardH - 28) / 2, 28, 28);
            if (g != null)
            {
                if (cr.Contains(mouse) || open) Fill(g, cr, Theme.CardHover, 14);
                Chevron(g, new Point(cr.X + 14, cr.Y + 14), open ? 1 : 0, Theme.TextC);
            }
            hits.Add(new Hit { R = cr, Do = () => Expand(mk) });
        }
        if (!open) return y + CardH;

        // details, inside the same card; a dot marks a value that changes when you press Apply
        int dy = y + CardH;
        if (g != null) using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, r.X + 16, dy, r.Right - 16, dy);
        dy += 10;
        int cx = r.X + CtlX, cw = r.Right - 16 - cx;

        Label(g, "Main display", r.X + 16, dy, pMain == m.Key);
        Switch(g, new Rectangle(r.Right - 16 - 42, dy + (RowH - 22) / 2, 42, 22), WantMain() == m.Key, () => MakeMain(mm));
        dy += RowH;

        Label(g, "Rotation", r.X + 16, dy, pRot.ContainsKey(m.Key));
        Segmented(g, new Rectangle(cx, dy + 4, cw, RowH - 8), new[] { "0°", "90°", "180°", "270°" }, WantRot(m), o => Rotate(mm, o));
        dy += RowH;

        var wm = WantMode(m);
        Label(g, "Resolution", r.X + 16, dy, pMode.ContainsKey(m.Key) && curMode != null && (wm[0] != curMode[0] || wm[1] != curMode[1]));
        var rr = new Rectangle(cx, dy + 4, cw, RowH - 8);
        Dropdown(g, rr, wm != null ? wm[0] + " × " + wm[1] : "—", () => PickResolution(mm, rr));
        dy += RowH;

        Label(g, "Refresh rate", r.X + 16, dy, pMode.ContainsKey(m.Key) && curMode != null && wm[2] != curMode[2]);
        var fr = new Rectangle(cx, dy + 4, cw, RowH - 8);
        Dropdown(g, fr, wm != null ? Ccd.HzLabel(wm[2]) : "—", () => PickRefresh(mm, fr));
        dy += RowH;

        Label(g, "HDR", r.X + 16, dy, pHdr.ContainsKey(m.Key));
        int hs = WantHdr(m);
        if (hs == 0) { if (g != null) Txt(g, "Not supported", FSub, new Rectangle(cx, dy, cw, RowH), Theme.Dim, TextFormatFlags.Right | TextFormatFlags.VerticalCenter); }
        else Switch(g, new Rectangle(r.Right - 16 - 42, dy + (RowH - 22) / 2, 42, 22), hs == 2, () => ToggleHdr(mm));
        return r.Bottom;
    }

    class Setting { public string Name, Sub; public Func<bool> Get; public Action<bool> Set; }

    List<Setting> SettingRows()
    {
        return new List<Setting>
        {
            new Setting { Name = "Use an Apply button", Sub = "Tick first, then Apply. Off: changes happen at once.",
                Get = () => Prefs.ApplyButton, Set = v => { Prefs.Change(() => Prefs.ApplyButton = v); ClearPending(); } },
            new Setting { Name = "Ask before keeping changes", Sub = "15-second undo box after every change",
                Get = () => Prefs.Confirm, Set = v => { Prefs.Change(() => Prefs.Confirm = v); } },
            new Setting { Name = "Light mode", Sub = "Light colours for the panel, menus and buttons",
                Get = () => Prefs.Light, Set = v => { Prefs.Change(() => Prefs.Light = v); Theme.Set(v); } },
            new Setting { Name = "Start with Windows", Sub = Installer.RunningInstalled ? "Starts the moment you sign in" : "Only for the installed copy",
                Get = () => Prefs.Startup && !Installer.StartupOffInWindows, Set = v => { Prefs.Change(() => Prefs.Startup = v); if (Installer.RunningInstalled) Installer.SetStartup(v, true); } },
            new Setting { Name = "Restore my setup after sleep", Sub = "Puts your screens back if Windows reshuffles them",
                Get = () => Prefs.RestoreAfterSleep, Set = v => { Prefs.Change(() => Prefs.RestoreAfterSleep = v); } },
        };
    }

    int LayoutSettings(Graphics g, int y)
    {
        y = Header(g, y, "Settings", true);
        foreach (var st in SettingRows())
        {
            var r = new Rectangle(Pad, y, W - Pad * 2, CardH);
            Fill(g, r, r.Contains(mouse) ? Theme.CardHover : Theme.Card, 8);
            if (g != null)
            {
                Txt(g, st.Name, FName, new Point(r.X + 16, y + 10), Theme.TextC);
                Txt(g, st.Sub, FSub, new Rectangle(r.X + 16, y + 34, r.Width - 16 - 70, 18), Theme.Dim, TextFormatFlags.EndEllipsis);
            }
            var s = st;
            Action flip = () => { try { s.Set(!s.Get()); status = ""; } catch (Exception ex) { status = ex.Message; } Invalidate(); };
            hits.Add(new Hit { R = r, Do = flip });
            Switch(g, new Rectangle(r.Right - 16 - 42, y + (CardH - 22) / 2, 42, 22), st.Get(), flip);
            y += CardH + 8;
        }
        if (g != null) Txt(g, "Monitors " + Installer.Version + (Program.Hotkey != null ? "   ·   " + Program.Hotkey + " opens this panel" : ""), FSub, new Point(Pad, y + 4), Theme.Dim);
        y += 24;
        y = Status(g, y);
        return y + Pad - 4;
    }

    int LayoutGroupEditor(Graphics g, int y)
    {
        y = Header(g, y, editOriginal == null ? "New group" : "Edit group", true);

        Section(g, "NAME", y); y += 20;
        var nb = new Rectangle(Pad, y, W - Pad * 2, 36);
        Fill(g, nb, Theme.Sunken, 6);
        if (g != null) using (var gp = Round(nb, 6)) using (var pen = new Pen(nameBox.Focused ? Theme.Accent : Theme.Line)) g.DrawPath(pen, gp);
        var nbPx = Px(nb);
        var tb = new Rectangle(nbPx.X + Px(10), nbPx.Y + (nbPx.Height - nameBox.PreferredHeight) / 2, nbPx.Width - Px(20), nameBox.PreferredHeight);
        if (nameBox.Bounds != tb) nameBox.Bounds = tb;
        y += 36 + 18;

        // the two zones: drag screens between them (or click a screen to move it)
        var all = mons.Select(m => m.Name).ToList();
        foreach (var n in editOn) if (!all.Contains(n)) all.Add(n);    // screens in the group that aren't connected now
        var outside = all.Where(n => !editOn.Contains(n)).ToList();

        Section(g, "IN THIS GROUP  ·  click ★ to pick the main screen", y); y += 20;
        zoneIn = ZoneRect(y, editOn);
        DrawZone(g, zoneIn, editOn, true, "Drag screens here");
        y = zoneIn.Bottom + 16;

        Section(g, "OTHER SCREENS", y); y += 20;
        zoneOut = ZoneRect(y, outside);
        DrawZone(g, zoneOut, outside, false, "All screens are in the group");
        y = zoneOut.Bottom + 16;

        // floating chip while dragging
        if (g != null && dragging && dragName != null)
        {
            var hot = zoneIn.Contains(mouse) ? zoneIn : zoneOut.Contains(mouse) ? zoneOut : Rectangle.Empty;
            if (hot != Rectangle.Empty) using (var gp = Round(hot, 8)) using (var pen = new Pen(Theme.Accent, 2f)) g.DrawPath(pen, gp);
            int w = TextW(dragName, FBtn) + 28;
            var fr = new Rectangle(mouse.X - w / 2, mouse.Y - 15, w, 30);
            Fill(g, fr, Theme.Accent, 15);
            Txt(g, dragName, FBtn, fr, Theme.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        if (g != null) using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, Pad, y, W - Pad, y);
        y += 12;
        int third = (W - Pad * 2 - 16) / 3;
        if (editOriginal != null)
        {
            string orig = editOriginal;
            Button(g, new Rectangle(Pad, y, third, 36), "Delete", false, () => { Groups.Remove(orig); GoTo(0); }, false, true);
        }
        Button(g, new Rectangle(Pad + third + 8, y, third, 36), "Cancel", false, () => GoTo(0));
        Button(g, new Rectangle(Pad + (third + 8) * 2, y, third, 36), "Save", true, SaveEditedGroup);
        y += 36;
        y = Status(g, y);
        return y + Pad;
    }

    Rectangle ZoneRect(int y, List<string> items)
    {
        int rows = 1, x = Pad + 10;
        foreach (var n in items)
        {
            int w = ChipW(n);
            if (x + w > W - Pad - 10) { rows++; x = Pad + 10; }
            x += w + 8;
        }
        return new Rectangle(Pad, y, W - Pad * 2, 20 + rows * 30 + (rows - 1) * 8);
    }

    int ChipW(string n) { return Math.Min(W - Pad * 2 - 20, TextW(n, FBtn) + 28 + 22); }

    void DrawZone(Graphics g, Rectangle z, List<string> items, bool inGroup, string empty)
    {
        if (g != null)
        {
            Fill(g, z, Theme.Sunken, 8);
            using (var gp = Round(z, 8)) using (var pen = new Pen(Theme.Line) { DashStyle = inGroup ? DashStyle.Dash : DashStyle.Solid }) g.DrawPath(pen, gp);
            if (items.Count == 0) Txt(g, empty, FSub, z, Theme.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        int x = z.X + 10, y = z.Y + 10;
        foreach (var n in items)
        {
            int w = ChipW(n);
            if (x + w > z.Right - 10) { x = z.X + 10; y += 38; }
            var r = new Rectangle(x, y, w, 30);
            bool connected = mons.Any(m => m.Name == n);
            bool isMain = inGroup && editMain == n && editOn.Count > 1;
            var name = n;
            if (g != null && !(dragging && dragName == n))
            {
                Fill(g, r, isMain ? Theme.AccentSoft : r.Contains(mouse) ? Theme.CardHover : Theme.Card, 15);
                using (var gp = Round(r, 15)) using (var pen = new Pen(isMain ? Theme.Accent : Theme.Line)) g.DrawPath(pen, gp);
                Txt(g, inGroup ? "★" : "+", FIcon, new Rectangle(r.X + 6, r.Y, 20, r.Height),
                    inGroup ? (isMain ? Theme.Accent : Theme.Line) : Theme.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Txt(g, n + (connected ? "" : " (not connected)"), FBtn, new Rectangle(r.X + 24, r.Y, r.Width - 30, r.Height),
                    connected ? Theme.TextC : Theme.Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            if (inGroup)
            {
                hits.Add(new Hit { R = r, Drag = name, Do = () => RemoveFromGroup(name) });
                hits.Add(new Hit { R = new Rectangle(r.X, r.Y, 26, r.Height), Drag = name, Do = () => { editMain = name; Invalidate(); } });
            }
            else hits.Add(new Hit { R = r, Drag = name, Do = () => AddToGroup(name) });
            x += w + 8;
        }
    }

    // ---------- building blocks (one look everywhere) ----------

    int Header(Graphics g, int y, string title, bool back)
    {
        int tx = Pad - 2;
        if (back)
        {
            var br = new Rectangle(Pad - 4, y, 28, 28);
            if (g != null) { if (br.Contains(mouse)) Fill(g, br, Theme.CardHover, 6); Chevron(g, new Point(br.X + 14, br.Y + 14), 2, Theme.TextC); }
            hits.Add(new Hit { R = br, Do = () => GoTo(0) });
            tx = Pad + 30;
        }
        if (g != null) Txt(g, title, FTitle, new Point(tx, y), Theme.TextC);
        IconButton(g, new Rectangle(W - Pad - 28, y, 28, 28), "✕", () => Hide());
        if (!back) IconButton(g, new Rectangle(W - Pad - 28 - 34, y, 28, 28), "⚙", () => GoTo(1));
        return y + 28 + 16;
    }

    void Section(Graphics g, string text, int y)
    {
        if (g != null) Txt(g, text, FSec, new Point(Pad + 2, y), Theme.Dim);
    }

    void Label(Graphics g, string text, int x, int y, bool changed)
    {
        if (g == null) return;
        if (changed) using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, x - 10, y + RowH / 2 - 3, 6, 6);
        Txt(g, text, FLabel, new Rectangle(x, y, CtlX - 16, RowH), changed ? Theme.Accent : Theme.TextC, TextFormatFlags.VerticalCenter);
    }

    void IconButton(Graphics g, Rectangle r, string glyph, Action a)
    {
        if (g != null)
        {
            if (r.Contains(mouse)) Fill(g, r, Theme.CardHover, 6);
            Txt(g, glyph, FIcon, r, Theme.TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        hits.Add(new Hit { R = r, Do = a });
    }

    void Button(Graphics g, Rectangle r, string text, bool primary, Action a, bool disabled = false, bool danger = false)
    {
        if (g != null)
        {
            bool hov = r.Contains(mouse) && !disabled;
            Color bg = primary ? (disabled ? Theme.Off : hov ? Theme.AccentHover : Theme.Accent) : (hov ? Theme.CardHover : Theme.Card);
            Color fg = primary ? (disabled ? Theme.Dim : Theme.OnAccent) : disabled ? Theme.Line : danger ? Theme.Warn : Theme.TextC;
            Fill(g, r, bg, 6);
            Txt(g, text, primary ? FName : FBtn, r, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        if (!disabled) hits.Add(new Hit { R = r, Do = a });
    }

    void Chip(Graphics g, Rectangle r, string text, bool active, Action a, bool ghost)
    {
        if (g != null)
        {
            bool hov = r.Contains(mouse);
            Fill(g, r, active ? Theme.AccentSoft : hov ? Theme.CardHover : ghost ? Theme.Bg : Theme.Card, r.Height / 2);
            using (var gp = Round(r, r.Height / 2)) using (var pen = new Pen(active ? Theme.Accent : Theme.Line) { DashStyle = ghost ? DashStyle.Dash : DashStyle.Solid }) g.DrawPath(pen, gp);
            Txt(g, text, FBtn, r, active ? Theme.Accent : ghost ? Theme.Dim : Theme.TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        hits.Add(new Hit { R = r, Do = a });
    }

    void Switch(Graphics g, Rectangle sw, bool on, Action a)
    {
        if (g != null)
        {
            Fill(g, sw, on ? Theme.Accent : Theme.Off, sw.Height / 2);
            using (var b = new SolidBrush(on ? Theme.OnAccent : Theme.Knob)) g.FillEllipse(b, on ? sw.Right - 18 : sw.X + 4, sw.Y + 4, 14, 14);
        }
        hits.Add(new Hit { R = Rectangle.Inflate(sw, 4, 6), Do = a });
    }

    void Segmented(Graphics g, Rectangle r, string[] parts, int selected, Action<int> pick)
    {
        int w = r.Width / parts.Length;
        if (g != null)
        {
            Fill(g, r, Theme.Sunken, 6);
            using (var gp = Round(r, 6)) using (var pen = new Pen(Theme.Line)) g.DrawPath(pen, gp);
        }
        for (int i = 0; i < parts.Length; i++)
        {
            var sr = new Rectangle(r.X + i * w, r.Y, i == parts.Length - 1 ? r.Right - (r.X + i * w) : w, r.Height);
            if (g != null)
            {
                var inner = Rectangle.Inflate(sr, -2, -2);
                if (i == selected) { Fill(g, inner, Theme.AccentSoft, 5); using (var gp = Round(inner, 5)) using (var pen = new Pen(Theme.Accent)) g.DrawPath(pen, gp); }
                else if (sr.Contains(mouse)) Fill(g, inner, Theme.CardHover, 5);
                Txt(g, parts[i], FBtn, sr, i == selected ? Theme.Accent : Theme.TextC, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            int ii = i;
            hits.Add(new Hit { R = sr, Do = () => pick(ii) });
        }
    }

    void Dropdown(Graphics g, Rectangle r, string text, Action a)
    {
        if (g != null)
        {
            Fill(g, r, r.Contains(mouse) ? Theme.CardHover : Theme.Sunken, 6);
            using (var gp = Round(r, 6)) using (var pen = new Pen(Theme.Line)) g.DrawPath(pen, gp);
            Txt(g, text, FBtn, new Rectangle(r.X + 10, r.Y, r.Width - 34, r.Height), Theme.TextC, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            Chevron(g, new Point(r.Right - 14, r.Y + r.Height / 2), 0, Theme.Dim);
        }
        hits.Add(new Hit { R = r, Do = a });
    }

    int Status(Graphics g, int y)
    {
        if (status == "") return y;
        y += 10;
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        int h = (int)Math.Ceiling(TextRenderer.MeasureText(status, FSub, new Size(Px(W - Pad * 2), 0), flags).Height / k);
        if (g != null) Txt(g, status, FSub, new Rectangle(Pad, y, W - Pad * 2, h), Theme.Warn, flags);
        return y + h;
    }

    // dir: 0 down, 1 up, 2 left
    static void Chevron(Graphics g, Point c, int dir, Color col)
    {
        Point[] p = dir == 0 ? new[] { new Point(c.X - 5, c.Y - 2), new Point(c.X, c.Y + 3), new Point(c.X + 5, c.Y - 2) }
                  : dir == 1 ? new[] { new Point(c.X - 5, c.Y + 2), new Point(c.X, c.Y - 3), new Point(c.X + 5, c.Y + 2) }
                  : new[] { new Point(c.X + 2, c.Y - 5), new Point(c.X - 3, c.Y), new Point(c.X + 2, c.Y + 5) };
        using (var pen = new Pen(col, 1.8f)) g.DrawLines(pen, p);
    }

    static void Fill(Graphics g, Rectangle r, Color c, int rad)
    {
        if (g == null) return;
        using (var gp = Round(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, gp);
    }

    static GraphicsPath Round(Rectangle r, int rad)
    {
        var gp = new GraphicsPath(); int d = Math.Max(2, rad * 2);
        gp.AddArc(r.X, r.Y, d, d, 180, 90); gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90); gp.CloseFigure(); return gp;
    }

    // For --snapshot: render a page without showing the window.
    public Bitmap Render(Screen on, int startPage, bool expandHere)
    {
        Reload(on);
        if (startPage == 2) EditGroup(null);
        page = startPage;
        if (expandHere && here != null) { expanded = here; LoadDetails(); }
        Measure();
        var bmp = new Bitmap(Width, Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Theme.Bg); g.SmoothingMode = SmoothingMode.AntiAlias; g.ScaleTransform(k, k); DoLayout(g); g.ResetTransform();
            using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
        if (page == 2) { var h = nameBox.Handle; nameBox.DrawToBitmap(bmp, nameBox.Bounds); }
        return bmp;
    }
}

// Menus in the same colours as the panel (drop-downs, tray menu, taskbar-button menu).
class ThemedColors : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
    public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
    public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
    public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
    public override Color MenuBorder { get { return Theme.Border; } }
    public override Color MenuItemBorder { get { return Theme.CardHover; } }
    public override Color MenuItemSelected { get { return Theme.CardHover; } }
    public override Color MenuItemSelectedGradientBegin { get { return Theme.CardHover; } }
    public override Color MenuItemSelectedGradientEnd { get { return Theme.CardHover; } }
    public override Color MenuItemPressedGradientBegin { get { return Theme.CardHover; } }
    public override Color MenuItemPressedGradientEnd { get { return Theme.CardHover; } }
    public override Color CheckBackground { get { return Theme.Card; } }
    public override Color CheckSelectedBackground { get { return Theme.CardHover; } }
    public override Color CheckPressedBackground { get { return Theme.CardHover; } }
    public override Color SeparatorDark { get { return Theme.Border; } }
    public override Color SeparatorLight { get { return Theme.Card; } }
}

class ThemedRenderer : ToolStripProfessionalRenderer
{
    public ThemedRenderer() : base(new ThemedColors()) { RoundedEdges = false; }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? Theme.TextC : Theme.Dim; base.OnRenderItemText(e); }
    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Theme.TextC; base.OnRenderArrow(e); }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle; e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Theme.Accent, 2f))
            e.Graphics.DrawLines(pen, new[] { new Point(r.X + 3, r.Y + r.Height / 2), new Point(r.X + r.Width / 2 - 1, r.Bottom - 4), new Point(r.Right - 3, r.Y + 4) });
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
        BackColor = Theme.Bg; Size = new Size(Ui.S(420), Ui.S(150)); Font = new Font("Segoe UI", 10f);
        var title = new Label { Text = "Keep these display settings?", ForeColor = Theme.TextC, Font = new Font("Segoe UI Semibold", 13f), Location = new Point(Ui.S(20), Ui.S(16)), AutoSize = true };
        countdown = new Label { ForeColor = Theme.Dim, Location = new Point(Ui.S(20), Ui.S(50)), Size = new Size(Ui.S(380), Ui.S(22)) };
        var keepBtn = new Button { Text = "Keep changes", Location = new Point(Ui.S(20), Ui.S(92)), Size = new Size(Ui.S(180), Ui.S(38)), FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent, ForeColor = Theme.OnAccent };
        var revertBtn = new Button { Text = "Revert", Location = new Point(Ui.S(220), Ui.S(92)), Size = new Size(Ui.S(180), Ui.S(38)), FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.TextC };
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
    const int BtnW = 62, BtnH = 32;
    public static Size BtnSize { get { return new Size(Ui.S(BtnW), Ui.S(BtnH)); } }
    const int IconW = 44;    // left part opens the panel, right part (the arrow) opens this screen's quick settings
    readonly Action onClick; readonly Action<ScreenButton> onMoved, onArrow;
    Point down; bool pressed, dragging; public bool Dragging { get { return dragging; } } int hover = -1;   // -1 none, 0 icon, 1 arrow
    public bool UserPlaced;

    public ScreenButton(string screenName, Action click, Action<ScreenButton> moved, Action<ScreenButton> arrow)
    {
        ScreenName = screenName; onClick = click; onMoved = moved; onArrow = arrow;
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        Size = BtnSize; BackColor = Theme.Card; DoubleBuffered = true; Cursor = Cursors.Hand;
        MinimizeBox = false; MaximizeBox = false; ControlBox = false;
        using (var gp = RoundRect(new Rectangle(0, 0, Width, Height), Ui.S(7))) Region = new Region(gp);
        var tip = new ToolTip(); tip.SetToolTip(this, "Monitors - click to switch, arrow for this screen's settings, drag to move");
        MouseMove += (s, e) => { int h = e.X >= Ui.S(IconW) ? 1 : 0; if (h != hover) { hover = h; Invalidate(); } };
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
            else if (e.X >= Ui.S(IconW)) onArrow(this);
            else onClick();
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Monitors panel", null, (s, e) => onClick());
        menu.Items.Add("This screen's settings", null, (s, e) => onArrow(this));
        menu.Opening += (s, e) => menu.Renderer = new ThemedRenderer();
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
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.ScaleTransform(Ui.K, Ui.K);
        const int Width = BtnW, Height = BtnH;   // drawn in 96-dpi units
        using (var b = new SolidBrush(Theme.Card)) g.FillRectangle(b, 0, 0, Width, Height);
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
    delegate bool EnumProc(IntPtr h, IntPtr l);
    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc p, uint pid, uint tid, uint flags);
    struct RECT { public int L, T, R, B; }
    readonly WinEventProc onForeground;   // kept here so it isn't garbage-collected while Windows still calls it

    readonly Dictionary<string, ScreenButton> buttons = new Dictionary<string, ScreenButton>();
    readonly Action open; readonly Action<string> openScreen;
    readonly string posFile = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorSwitch", "positions.txt");
    readonly Dictionary<string, Point> saved = new Dictionary<string, Point>();
    string layoutSig = "";
    readonly System.Windows.Forms.Timer timer;

    public ScreenButtons(Action openPanel, Action<string> openForScreen)
    {
        open = openPanel; openScreen = openForScreen;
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
        // Clicking the taskbar puts it in front of our button; come back right away instead of at the next tick.
        // (EVENT_SYSTEM_FOREGROUND, delivered to this thread; nothing is loaded into other programs.)
        onForeground = (hook, ev, h, obj, child, thread, time) => Tick();
        SetWinEventHook(3, 3, IntPtr.Zero, onForeground, 0, 0, 0 /*WINEVENT_OUTOFCONTEXT*/ | 2 /*WINEVENT_SKIPOWNPROCESS*/);
        Tick();
    }

    // Desktop, taskbars, Start, search, Alt+Tab and task view: never a "fullscreen program", even when they cover a screen.
    static readonly HashSet<string> ShellClasses = new HashSet<string> { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame", "ForegroundStaging", "EdgeUiInputTopWndClass" };

    // A program window as fullscreen detection sees it, front to back.
    public class Win32Window { public Rectangle R; public bool FramedMax; }

    static List<Win32Window> WindowsFrontToBack()
    {
        var list = new List<Win32Window>();
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            int ex = GetWindowLong(h, -20);
            if ((ex & (0x80 | 0x20 | 0x08000000)) != 0) return true;                 // tool, click-through and no-activate windows (overlays, our buttons)
            int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
            RECT r; if (!GetWindowRect(h, out r) || r.R <= r.L || r.B <= r.T) return true;
            if (ShellClasses.Contains(Win.ClassOf(h))) return true;
            list.Add(new Win32Window { R = Rectangle.FromLTRB(r.L, r.T, r.R, r.B), FramedMax = Win.IsZoomed(h) && (GetWindowLong(h, -16) & 0x00C40000) != 0 });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // Is a fullscreen program what you see on this screen? Looks at every screen by itself, not only at the window you're working in.
    // On a screen without a taskbar an ordinary maximized window covers everything too; that isn't fullscreen.
    public static bool FullscreenOn(Rectangle bounds, Rectangle work, IEnumerable<Win32Window> frontToBack)
    {
        foreach (var w in frontToBack)
        {
            if (w.R.Contains(bounds)) return !(w.FramedMax && work == bounds);
            var part = Rectangle.Intersect(w.R, bounds);
            if ((long)part.Width * part.Height * 2 > (long)bounds.Width * bounds.Height) return false;   // a normal window covers most of it
        }
        return false;
    }

    public void ForceRebuild() { layoutSig = ""; }

    static string Sig() { return string.Join(";", Screen.AllScreens.Select(s => s.DeviceName + s.Bounds + s.WorkingArea)); }

    void Tick()
    {
        try
        {
            var sig = Sig();
            if (sig != layoutSig) { layoutSig = sig; Rebuild(); }
            var windows = WindowsFrontToBack();
            foreach (var sc in Screen.AllScreens)
            {
                ScreenButton b; if (!buttons.TryGetValue(sc.DeviceName, out b)) continue;
                if (b.Dragging) continue;
                if (FullscreenOn(sc.Bounds, sc.WorkingArea, windows)) { if (b.Visible) b.Hide(); }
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
                b = new ScreenButton(sc.DeviceName, open, Moved, x => openScreen(x.ScreenName));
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
        if (saved.TryGetValue(b.MonitorName, out off))
        {
            b.UserPlaced = true; b.Location = Clamp(FromEdge(off, sc.Bounds), b, sc);
            var edge = ToEdge(b.Location, b.Size, sc.Bounds);
            if (edge != off && off.X >= 0 && off.Y >= 0) { saved[b.MonitorName] = edge; SavePositions(); }   // saved by 1.4.1 or older
            return;
        }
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

    // A dragged spot is kept from the nearest edges (negative = from the right / bottom), so the button stays on the taskbar
    // when the screen is rotated or its resolution changes.
    public static Point ToEdge(Point at, Size size, Rectangle bd)
    {
        int x = at.X - bd.X, y = at.Y - bd.Y;
        return new Point(x + size.Width / 2 > bd.Width / 2 ? x - bd.Width : x, y + size.Height / 2 > bd.Height / 2 ? y - bd.Height : y);
    }
    public static Point FromEdge(Point off, Rectangle bd) { return new Point(off.X < 0 ? bd.Right + off.X : bd.X + off.X, off.Y < 0 ? bd.Bottom + off.Y : bd.Y + off.Y); }

    static Point Clamp(Point p, ScreenButton b, Screen sc)
    {
        var bd = sc.Bounds;
        return new Point(Math.Max(bd.Left, Math.Min(p.X, bd.Right - b.Width)), Math.Max(bd.Top, Math.Min(p.Y, bd.Bottom - b.Height)));
    }

    void Moved(ScreenButton b)
    {
        var sc = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == b.ScreenName) ?? Screen.FromControl(b);
        if (!b.UserPlaced) { saved.Remove(b.MonitorName); b.Location = DefaultSpot(b, sc); }
        else { b.Location = Clamp(b.Location, b, sc); saved[b.MonitorName] = ToEdge(b.Location, b.Size, sc.Bounds); }
        SavePositions();
    }

    void SavePositions()
    {
        try { System.IO.File.WriteAllLines(posFile, saved.Select(kv => kv.Key + "|" + kv.Value.X + "|" + kv.Value.Y)); } catch { }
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
    public const string Version = "1.6.0";
    const string AppName = "Monitors (MonitorSwitch)";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MonitorSwitch";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool DeleteFile(string path);

    public static string DirForTests = null;   // set only by tests\Tests.cs, so tests never touch the real settings
    public static string Dir
    {
        get
        {
            if (DirForTests != null) return DirForTests;
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root) || !System.IO.Path.IsPathRooted(root)) throw new Exception("Can't find your AppData\\Local folder.");
            return System.IO.Path.Combine(root, "MonitorSwitch");
        }
    }
    static readonly string[] OurFiles = { "MonitorSwitch.exe", "positions.txt", "MonitorSwitch.ico", "prefs.txt", "error.log", "groups.txt", "prefs.txt.tmp", "groups.txt.tmp", "layouts.txt", "layouts.txt.tmp" };
    public static string Exe { get { return System.IO.Path.Combine(Dir, "MonitorSwitch.exe"); } }
    static string Self { get { return System.IO.Path.GetFullPath(Application.ExecutablePath); } }
    public static bool RunningInstalled { get { return string.Equals(Self, System.IO.Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase); } }

    static string StartupLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "MonitorSwitch.lnk"); } }
    static string MenuLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Monitors.lnk"); } }
    static string UninstallLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Uninstall Monitors.lnk"); } }
    static string DesktopLnk { get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Monitors.lnk"); } }

    // Double-clicked from Downloads etc.: the setup window (Install, or Update / Uninstall when already installed).
    public static int Prompt() { return SetupWindow.Run(false); }

    public static Version InstalledVersion
    {
        get { try { return System.IO.File.Exists(Exe) ? new Version(FileVersionInfo.GetVersionInfo(Exe).FileVersion) : null; } catch { return null; } }
    }
    public static Version MyVersion { get { return typeof(Installer).Assembly.GetName().Version; } }

    public static void StartInstalled() { Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Dir }); }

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

    // --uninstall (Start menu, Settings > Apps): removes at once, then says so. Windows' Apps page already asks first.
    public static int Uninstall(bool quiet)
    {
        RemoveAll();
        if (!quiet) SetupWindow.Run(true);
        if (RunningInstalled) DeleteSelfAfterExit();
        return 0;
    }

    // Removes everything Install added. Our own exe is left only while it is the one running (see DeleteSelfAfterExit).
    public static void RemoveAll()
    {
        StopOthers();
        try { SetStartup(false); } catch { }
        foreach (var l in new[] { StartupLnk, MenuLnk, UninstallLnk }) TryDelete(l);
        if (ShortcutPointsHere(DesktopLnk)) TryDelete(DesktopLnk);
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        // Only ever delete our own files, then the folder if (and only if) it's now empty.
        foreach (var f in OurFiles) if (!(RunningInstalled && f == "MonitorSwitch.exe")) TryDelete(System.IO.Path.Combine(Dir, f));
        if (!RunningInstalled) { try { System.IO.Directory.Delete(Dir, false); } catch { } }
    }

    // Our own exe is still running, so a hidden cmd removes it (and the then-empty folder) once we have exited.
    // The path is built only from %LOCALAPPDATA%; refuse anything cmd could misread.
    static void DeleteSelfAfterExit()
    {
        string dir = Dir;
        if (dir.IndexOfAny(new[] { '"', '%', '^', '&', '|', '<', '>', '!' }) >= 0) return;
        string cmd = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Process.Start(new ProcessStartInfo(cmd, "/d /c ping -n 3 127.0.0.1 >nul & del /f /q \"" + Exe + "\" & rmdir \"" + dir + "\"")
            { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory });
    }

    // Start at sign-in: Windows' standard per-user Run entry (HKCU\...\Run), like most apps.
    // (1.3.0 used a Task Scheduler task created with schtasks.exe; Microsoft Defender's behaviour rules flag that pattern
    // from an unsigned program, so it was dropped. An old task of ours is removed through the Task Scheduler API.)
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "MonitorSwitch", OldTaskName = "MonitorSwitch";

    // Windows' own on/off record for each startup entry (what Task Manager and Settings > Apps > Startup show and change).
    // 02 = on, 03 = off. Seen 2026-12-15: with no record at all, Explorer skipped our entry at sign-in.
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static bool StartupOffInWindows
    {
        get
        {
            try { using (var a = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey)) { var v = a != null ? a.GetValue(RunName) as byte[] : null; return v != null && v.Length > 0 && (v[0] & 1) == 1; } }
            catch { return false; }
        }
    }

    // userAsked: the in-app switch was flipped, so the user's choice wins over an "off" set in Task Manager.
    // From install/update, an "off" set in Windows is left alone.
    public static void SetStartup(bool on, bool userAsked = false)
    {
        RemoveOldTask();
        TryDelete(StartupLnk);   // the pre-1.3 Startup-folder shortcut
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(RunName, "\"" + Exe + "\" --background");
            else
            {
                var v = k.GetValue(RunName) as string;   // only remove the entry if it is ours
                if (v != null && v.IndexOf(Exe, StringComparison.OrdinalIgnoreCase) >= 0) k.DeleteValue(RunName, false);
            }
        }
        try
        {
            using (var a = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ApprovedKey))
            {
                var cur = a.GetValue(RunName) as byte[];
                bool offInWindows = cur != null && cur.Length > 0 && (cur[0] & 1) == 1;
                if (on && (cur == null || userAsked || !offInWindows)) a.SetValue(RunName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
                else if (!on) a.DeleteValue(RunName, false);
            }
        }
        catch { }
    }

    // Deletes the 1.3.0 sign-in task, but only if it starts our own installed exe.
    static void RemoveOldTask()
    {
        object svc = null, folder = null, task = null, def = null, actions = null, action = null;
        try
        {
            var t = Type.GetTypeFromProgID("Schedule.Service"); if (t == null) return;
            svc = Activator.CreateInstance(t);
            Call(svc, "Connect", Type.Missing, Type.Missing, Type.Missing, Type.Missing);
            folder = Call(svc, "GetFolder", "\\");
            try { task = Call(folder, "GetTask", OldTaskName); } catch { return; }   // no such task
            def = Prop(task, "Definition"); actions = Prop(def, "Actions");
            if ((int)Prop(actions, "Count") != 1) return;
            action = actions.GetType().InvokeMember("Item", System.Reflection.BindingFlags.GetProperty, null, actions, new object[] { 1 });
            if ((int)Prop(action, "Type") != 0) return;                            // 0 = start a program
            string path = ((string)Prop(action, "Path") ?? "").Trim().Trim('"');
            if (string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase))
                Call(folder, "DeleteTask", OldTaskName, 0);
        }
        catch { }
        finally
        {
            foreach (var o in new[] { action, actions, def, task, folder, svc })
                if (o != null && Marshal.IsComObject(o)) try { Marshal.FinalReleaseComObject(o); } catch { }
        }
    }

    static object Call(object o, string name, params object[] args) { return o.GetType().InvokeMember(name, System.Reflection.BindingFlags.InvokeMethod, null, o, args); }
    static object Prop(object o, string name) { return o.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, o, null); }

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

// The setup window: what you see when you double-click the downloaded exe. One click installs (or updates);
// when it is already installed, one click uninstalls. Also says "removed" after an uninstall from the Start menu or Settings.
class SetupWindow : Form
{
    readonly float k;
    readonly Label title, body;
    readonly Button primary, second, cancel;
    bool removedMode;
    Button[] shown = new Button[0];   // the buttons in use (Control.Visible reads false until the window is on screen)
    int S(int v) { return (int)Math.Round(v * k); }

    public static int Run(bool removed)
    {
        try { Prefs.Load(); Theme.Light = Prefs.Light; } catch { }
        using (var w = new SetupWindow(removed)) { Application.Run(w); return w.result; }
    }
    int result = 1;

    SetupWindow(bool removed)
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = Math.Max(1f, g.DpiX / 96f);
        Text = "Monitors " + Installer.Version;
        Icon = Program.MakeIcon();
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.CenterScreen; ShowInTaskbar = true; KeyPreview = true;
        BackColor = Theme.Bg; ForeColor = Theme.TextC; Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(S(460), S(200));
        title = new Label { ForeColor = Theme.TextC, Font = new Font("Segoe UI Semibold", 14f), AutoSize = false, Location = new Point(S(24), S(20)), Size = new Size(S(412), S(32)) };
        body = new Label { ForeColor = Theme.Dim, AutoSize = false, Location = new Point(S(24), S(58)) };
        primary = MakeButton(true); second = MakeButton(false); cancel = MakeButton(false);
        cancel.Text = "Cancel"; cancel.Click += (s, e) => Close();
        Controls.AddRange(new Control[] { title, body, primary, second, cancel });
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Paint += (s, e) => { using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1); };
        // Borderless: drag anywhere on the background to move it.
        MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { Win.ReleaseCapture(); Win.SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); } };
        primary.Click += (s, e) => OnPrimary();
        second.Click += (s, e) => DoUninstall();
        if (removed) ShowRemoved(); else ShowChoice();
    }

    Button MakeButton(bool accent)
    {
        var b = new Button { FlatStyle = FlatStyle.Flat, Size = new Size(S(132), S(38)), Font = new Font("Segoe UI", 10f, accent ? FontStyle.Bold : FontStyle.Regular),
            BackColor = accent ? Theme.Accent : Theme.Card, ForeColor = accent ? Theme.OnAccent : Theme.TextC, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = accent ? 0 : 1; b.FlatAppearance.BorderColor = Theme.Border;
        b.FlatAppearance.MouseOverBackColor = accent ? Theme.AccentHover : Theme.CardHover;
        return b;
    }

    void ShowChoice()
    {
        var have = Installer.InstalledVersion; var mine = Installer.MyVersion;
        if (have == null)
        {
            title.Text = "Install Monitors";
            body.Text = "Puts a small button on every screen's taskbar for switching monitors on and off, picking the main display, " +
                        "rotating screens and changing resolution, refresh rate and HDR.\n\n" +
                        "Installs for you only, no admin rights. Starts now and whenever you sign in.";
            primary.Text = "Install"; Use(primary, cancel);
        }
        else
        {
            title.Text = "Monitors " + Short(have) + " is installed";
            body.Text = have < mine ? "Update it to version " + Installer.Version + ", or remove it from this PC."
                      : have > mine ? "This file is an older version (" + Installer.Version + "). You can put it back over the newer one, or remove Monitors from this PC."
                      : "This is the same version. You can reinstall it, or remove Monitors from this PC.";
            primary.Text = have < mine ? "Update" : have > mine ? "Install " + Installer.Version : "Reinstall";
            second.Text = "Uninstall"; Use(second, primary, cancel);
        }
        Layout3();
        ActiveControl = primary;
    }

    void ShowRemoved()
    {
        removedMode = true;
        title.Text = "Monitors has been removed";
        body.Text = "Everything it added is gone: the program, its shortcuts, its startup entry and its Apps entry. " +
                    "Your monitors stay set up exactly as they are.";
        primary.Text = "Close"; Use(primary);
        Layout3();
        ActiveControl = primary;
    }

    void Layout3()
    {
        int w = ClientSize.Width - S(48);
        var size = TextRenderer.MeasureText(body.Text, body.Font, new Size(w, 2000), TextFormatFlags.WordBreak);
        body.Size = new Size(w, size.Height + S(4));
        int y = body.Bottom + S(20);
        var buttons = shown.Where(b => b != second).ToList();
        foreach (var b in shown) b.Width = Math.Max(S(110), TextRenderer.MeasureText(b.Text, b.Font).Width + S(32));
        int x = ClientSize.Width - S(24);
        for (int i = buttons.Count - 1; i >= 0; i--) { x -= buttons[i].Width; buttons[i].Location = new Point(x, y); x -= S(10); }
        // Uninstall sits on the left, away from the main button.
        if (shown.Contains(second)) second.Location = new Point(S(24), y);
        ClientSize = new Size(ClientSize.Width, y + S(38) + S(24));
        CenterToScreen();
        Invalidate();
    }

    void Use(params Button[] list)
    {
        shown = list;
        foreach (var b in new[] { primary, second, cancel }) b.Visible = list.Contains(b);
    }

    static string Short(Version v) { return v.Major + "." + v.Minor + "." + v.Build; }

    void OnPrimary()
    {
        if (removedMode) { result = 0; Close(); return; }
        try { Installer.Install(); }
        catch (Exception ex) { Fail("Install failed: " + ex.Message); return; }
        try { Installer.StartInstalled(); } catch (Exception ex) { Fail("Installed, but it could not start: " + ex.Message); return; }
        result = 0; Close();
    }

    void DoUninstall()
    {
        try { Installer.RemoveAll(); }
        catch (Exception ex) { Fail("Uninstall failed: " + ex.Message); return; }
        result = 0;
        ShowRemoved();
    }

    void Fail(string msg)
    {
        body.Text = msg; body.ForeColor = Theme.Warn; Layout3();
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); Activate(); }
}

// Remembers the last setup you confirmed with "Keep changes", and puts it back if Windows changes it
// while the PC sleeps / is locked (Windows often reshuffles monitors on wake).
static class Prefs
{
    public static bool RestoreAfterSleep = true;
    public static bool Confirm = false;      // the 15-second "Keep these display settings?" box (off by default)
    public static bool Light = false;
    public static bool Startup = true;
    public static bool ApplyButton = true;   // tick changes first, then Apply (off: every click applies at once)
    public static List<string> On = new List<string>();
    public static string Main;
    static string FilePath { get { return System.IO.Path.Combine(Installer.Dir, "prefs.txt"); } }

    // Change a setting on top of what's in the file: the command line may have written it since the app started.
    public static void Change(Action set) { Load(); set(); Save(); }

    // Write next to the file, then swap, so a crash or power cut can't leave a half-written file.
    public static void WriteSafely(string file, IEnumerable<string> lines)
    {
        System.IO.File.WriteAllLines(file + ".tmp", lines);
        if (System.IO.File.Exists(file)) System.IO.File.Replace(file + ".tmp", file, null); else System.IO.File.Move(file + ".tmp", file);
    }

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
                else if (k == "applybutton") ApplyButton = v != "0";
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
            WriteSafely(FilePath, new[] { "restore=" + (RestoreAfterSleep ? "1" : "0"), "confirm=" + (Confirm ? "1" : "0"),
                "theme=" + (Light ? "light" : "dark"), "startup=" + (Startup ? "1" : "0"), "applybutton=" + (ApplyButton ? "1" : "0"), "main=" + (Main ?? ""), "on=" + string.Join("\t", On) });
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    public static void SaveCurrent()
    {
        var l = Ccd.List();
        var p = l.FirstOrDefault(m => m.Primary);
        Change(() => { On = l.Where(m => m.Active).Select(m => m.Name).ToList(); Main = p != null ? p.Name : null; });
        try { Layouts.Remember(l); } catch (Exception ex) { Log.Write(ex); }
    }

    // True while a screen of your setup isn't connected (yet): some take a while to come back after sleep.
    public static bool SomeMissing()
    {
        if (!RestoreAfterSleep || On.Count == 0) return false;
        var l = Ccd.List(); return On.Any(n => !l.Any(m => m.Name == n));
    }

    // Returns true if it changed anything.
    public static bool ApplyIfDrifted()
    {
        Load();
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

// How the screens were arranged, for each set of screens you have used. Only needed when Windows has forgotten it itself.
// layouts.txt: one line per set, name / x / y / width / height for each screen, separated by tabs.
static class Layouts
{
    static string FilePath { get { return System.IO.Path.Combine(Installer.Dir, "layouts.txt"); } }
    static string NamesOf(string line) { var f = line.Split('\t'); return string.Join("\t", f.Where((x, i) => i % 5 == 0)); }

    public static string Line(List<Ccd.Monitor> mons)
    {
        return string.Join("\t", mons.Where(m => m.Active).OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\t{4}", m.Name.Replace("\t", " "), m.X, m.Y, m.Width, m.Height)));
    }

    public static List<string> Merge(IEnumerable<string> old, string line)
    { return new[] { line }.Concat(old.Where(l => NamesOf(l) != NamesOf(line))).Take(20).ToList(); }

    public static void Remember(List<Ccd.Monitor> mons)
    {
        if (mons.Count(m => m.Active) < 2) return;
        var old = System.IO.File.Exists(FilePath) ? System.IO.File.ReadAllLines(FilePath) : new string[0];
        Prefs.WriteSafely(FilePath, Merge(old, Line(mons)));
    }

    // Where each active screen goes, or null if this set isn't known or a screen has another size now (they could overlap).
    public static Dictionary<string, Point> Find(IEnumerable<string> lines, List<Ccd.Monitor> mons)
    {
        string now = Line(mons), hit = lines.FirstOrDefault(l => NamesOf(l) == NamesOf(now)); if (hit == null) return null;
        string[] h = hit.Split('\t'), n = now.Split('\t'); if (h.Length != n.Length) return null;
        var act = mons.Where(m => m.Active).OrderBy(m => m.Name, StringComparer.Ordinal).ToList(); var at = new Dictionary<string, Point>();
        for (int i = 0; i < act.Count; i++)
        {
            int x, y; if (h[i * 5 + 3] != n[i * 5 + 3] || h[i * 5 + 4] != n[i * 5 + 4] || !int.TryParse(h[i * 5 + 1], out x) || !int.TryParse(h[i * 5 + 2], out y)) return null;
            at[act[i].Key] = new Point(x, y);
        }
        return at.Values.Any(p => p == Point.Empty) ? at : null;
    }

    public static void Reapply()
    {
        if (!System.IO.File.Exists(FilePath)) return;
        var at = Find(System.IO.File.ReadAllLines(FilePath), Ccd.List());
        if (at != null) Ccd.Guard(() => Ccd.Arrange(at));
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
            Prefs.WriteSafely(FilePath, All.Select(gr => gr.Name + "\t" + (gr.Main ?? "") + "\t" + string.Join("\t", gr.On)));
        }
        catch (Exception ex) { Log.Write(ex); }
    }

    // Saves a group; replaceName = the group being edited (it keeps its place in the list, even if renamed).
    public static void Save(string name, List<string> on, string main, string replaceName = null)
    {
        name = Clean(name); if (name.Length == 0 || on.Count == 0) return;
        var g = new Group { Name = name, Main = main, On = on.Select(Clean).ToList() };
        int at = All.FindIndex(gr => gr.Name.Equals(replaceName ?? name, StringComparison.OrdinalIgnoreCase));
        All.RemoveAll(gr => gr.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || (replaceName != null && gr.Name.Equals(replaceName, StringComparison.OrdinalIgnoreCase)));
        if (at < 0 || at > All.Count) All.Add(g); else All.Insert(at, g);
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

    // Switches to the group; returns how to undo it.
    public static Action Apply(Group gr)
    {
        var mons = Ccd.List();
        var want = mons.Where(m => gr.On.Contains(m.Name)).ToList();
        if (want.Count == 0) throw new Exception("None of the monitors in \"" + gr.Name + "\" are connected.");
        var before = mons.Where(m => m.Active).ToList();
        var was = Ccd.Snapshot.Take();
        bool sameSet = before.Select(m => m.Key).OrderBy(x => x).SequenceEqual(want.Select(m => m.Key).OrderBy(x => x));
        if (!sameSet) { Ccd.Apply(want); Thread.Sleep(1500); }
        var mm = Ccd.List().FirstOrDefault(m => m.Name == gr.Main && m.Active);
        if (mm != null && !mm.Primary && want.Count > 1) Ccd.SetPrimary(mm.Key);
        return () => was.Restore();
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

    public static string Hotkey = "Ctrl+Shift+Alt+M";   // null if both shortcuts were taken by other programs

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
        Ui.Init();
        Application.EnableVisualStyles();
        // Never die silently: log UI-thread errors and keep running; if a background thread crashes, restart.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => Log.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Log.Write(e.ExceptionObject as Exception);
            // Not if this copy was itself just restarted: then it would only crash in circles.
            try { if (Installer.RunningInstalled && !(args.Contains("--restarted") && (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds < 60)) Process.Start(new ProcessStartInfo(Installer.Exe, "--background --restarted") { UseShellExecute = false }); } catch { }
        };
        if (args.Length > 0 && args[0] == "--install") { try { Installer.Install(); return 0; } catch (Exception ex) { Log.Write(ex); return 1; } }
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
        // Taskbar arrow: the panel with that screen's card already open (a second click closes it).
        Action<string> showScreen = gdi => popup.BeginInvoke((Action)(() => { if (popup.ShowsScreen(gdi)) popup.Hide(); else popup.ShowOnCursorScreen(gdi); }));

        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() => { while (true) { ev.WaitOne(); show(); } }) { IsBackground = true }.Start();

        var hk = new HotkeyWindow(show);
        // Ctrl+Shift+Alt+M first: Windows 11 keeps Win+Ctrl+M for itself and refuses it. (Plain Ctrl+Alt would clash with AltGr.)
        string hotkey = "Ctrl+Shift+Alt+M";
        if (!Win.RegisterHotKey(hk.Handle, 1, 0x0002 | 0x0004 | 0x0001 | 0x4000, (uint)Keys.M))
            hotkey = Win.RegisterHotKey(hk.Handle, 1, 0x0008 | 0x0002 | 0x4000, (uint)Keys.M) ? "Win+Ctrl+M" : null;
        Hotkey = hotkey;
        var tray = new NotifyIcon { Icon = MakeIcon(), Text = hotkey != null ? "Monitors (" + hotkey + ")" : "Monitors", Visible = true };
        tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) show(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (s, e) => show());
        menu.Items.Add("All monitors on", null, (s, e) =>
        {
            List<Ccd.Monitor> all; Ccd.Snapshot was;
            try { all = Ccd.List(); was = Ccd.Snapshot.Take(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Monitors"); return; }
            if (all.All(m => m.Active)) return;
            try { Ccd.Apply(all); } catch (Exception ex) { MessageBox.Show(ex.Message, "Monitors"); return; }
            Changes.Done(() => was.Restore());
        });
        menu.Items.Add("Settings", null, (s, e) => popup.BeginInvoke((Action)(() => popup.ShowOnCursorScreen(null, 1))));
        var groupsItem = new ToolStripMenuItem("Groups");
        menu.Items.Insert(1, groupsItem);
        menu.Opening += (s, e) =>
        {
            menu.Renderer = new ThemedRenderer();
            groupsItem.DropDownItems.Clear();
            foreach (var gr in Groups.All)
            {
                var grp = gr;
                groupsItem.DropDownItems.Add(grp.Name, null, (s2, e2) => { try { Changes.Done(Groups.Apply(grp)); } catch (Exception ex) { MessageBox.Show(ex.Message, "Monitors"); } });
            }
            if (Groups.All.Count == 0) groupsItem.DropDownItems.Add(new ToolStripMenuItem("No groups yet - save one in the panel") { Enabled = false });
        };
        menu.Items.Add("-");
        menu.Items.Add("Quit", null, (s, e) => { tray.Visible = false; Application.Exit(); });
        tray.ContextMenuStrip = menu;

        var screenButtons = new ScreenButtons(show, showScreen);

        // After sleep, unlock or sign-in: put your confirmed setup back if Windows changed it, and rebuild the buttons.
        // Looks again a few times while one of your screens hasn't come back yet.
        System.Windows.Forms.Timer restoring = null;
        Action restoreSoon = () =>
        {
            if (restoring != null) restoring.Dispose();   // resume and unlock come right after each other
            int tries = 0;
            var t = restoring = new System.Windows.Forms.Timer { Interval = 4000 };
            t.Tick += (s, e) =>
            {
                t.Stop(); bool again = false;
                try { Prefs.ApplyIfDrifted(); again = ++tries < 6 && Prefs.SomeMissing(); } catch (Exception ex) { Log.Write(ex); }
                screenButtons.ForceRebuild();
                if (restoring != t) return;               // a newer round has taken over
                if (again) t.Start(); else { t.Dispose(); restoring = null; }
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

    // A command-line switch counts as your setup too; otherwise the next wake from sleep would undo it.
    static void Remember() { try { if (System.IO.Directory.Exists(Installer.Dir)) Prefs.SaveCurrent(); } catch (Exception ex) { Log.Write(ex); } }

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
                            m.Gdi, (m.Active ? m.Width + "x" + m.Height + " at " + m.X + "," + m.Y + "  " + Ccd.Monitor.OrientationNames[m.Orientation] : "") +
                            (m.Connection != null ? "  " + m.Connection : "") + (m.Headset ? "  VR headset" : ""));
                    return 0;
                case "--all": Ccd.Apply(mons); Remember(); return 0;
                case "--only":
                case "--set":
                {
                    var names = args[1].Split(',').Select(x => x.Trim()).ToList();
                    var pick = mons.Where(m => names.Any(n => m.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (pick.Count != names.Count) { Console.WriteLine("Unknown monitor name. Use --list."); return 2; }
                    Ccd.Apply(pick); Remember(); return 0;
                }
                case "--primary":
                {
                    var m = mons.FirstOrDefault(x => x.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                    if (m == null) { Console.WriteLine("Unknown monitor name."); return 2; }
                    Ccd.Guard(() => Ccd.SetPrimary(m.Key)); Remember(); return 0;
                }
                case "--orient":
                {
                    var m = mons.FirstOrDefault(x => x.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
                    if (m == null) { Console.WriteLine("Unknown monitor name."); return 2; }
                    int o = Array.FindIndex(new[] { "landscape", "portrait", "landscape-flipped", "portrait-flipped" }, n => n.Equals(args[2], StringComparison.OrdinalIgnoreCase));
                    if (o < 0) { Console.WriteLine("Orientation must be landscape, portrait, landscape-flipped or portrait-flipped."); return 2; }
                    Ccd.Guard(() => Ccd.SetOrientation(m.Gdi, o)); return 0;
                }
                case "--group":
                {
                    Groups.Load(); var gr = Groups.Find(args[1]);
                    if (gr == null) { Console.WriteLine("Unknown group. Groups: " + string.Join(", ", Groups.All.Select(x => x.Name))); return 2; }
                    Groups.Apply(gr); Remember(); return 0;
                }
                case "--settings":
                    Win.OpenDisplaySettingsOn(Screen.FromPoint(Cursor.Position)); return 0;
                case "--snapshot":
                {
                    Prefs.Load(); Groups.Load(); Theme.Light = args.Contains("light") || Prefs.Light;
                    foreach (var a in args) { float sc; if (a.StartsWith("scale=") && float.TryParse(a.Substring(6), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sc) && sc >= 1 && sc <= 4) Ui.K = sc; }
                    string mode = args.Length > 2 ? args[2] : "";
                    var bmp = new Popup().Render(Screen.FromPoint(Cursor.Position), mode == "settings" ? 1 : mode == "group" ? 2 : 0, mode == "open");
                    bmp.Save(args[1]); return 0;
                }
            }
            Console.WriteLine("Usage: --list | --group NAME | --only NAME | --set N1,N2 | --all | --primary NAME | --orient NAME landscape|portrait|landscape-flipped|portrait-flipped | --settings | --snapshot FILE [settings|open|group] [light] [scale=1.5]");
            return args[0] == "--help" || args[0] == "-h" || args[0] == "/?" ? 0 : 1;
        }
        catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
    }
}
