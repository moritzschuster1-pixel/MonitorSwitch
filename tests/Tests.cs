// Checks the logic that doesn't need to switch a real screen. Run with test.ps1; the release build runs it too.
// Never changes the display setup and never touches the real settings (it works in a temporary folder).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;

static class Tests
{
    static int failed;
    static void Check(string what, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; }
    static ScreenButtons.Win32Window W(int l, int t, int r, int b, bool framedMax = false)
    { return new ScreenButtons.Win32Window { R = Rectangle.FromLTRB(l, t, r, b), FramedMax = framedMax }; }
    static bool Full(Rectangle bounds, Rectangle work, params ScreenButtons.Win32Window[] w) { return ScreenButtons.FullscreenOn(bounds, work, w); }

    [STAThread]
    static int Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "MonitorSwitchTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir); Installer.DirForTests = dir;
        try { Buttons(); Safety(); Settings(dir); GroupsAndPanel(); Arrangement(); }
        catch (Exception ex) { Console.WriteLine(ex); failed++; }
        finally { Directory.Delete(dir, true); }
        Console.WriteLine(failed == 0 ? "All tests passed." : failed + " failed.");
        return failed == 0 ? 0 : 1;
    }

    static void Buttons()
    {
        var a = new Rectangle(0, 0, 2560, 1440); var aw = new Rectangle(0, 0, 2560, 1392);
        var b = new Rectangle(2560, 0, 2560, 1440);
        Check("maximized window with a taskbar: button stays", !Full(a, aw, W(-8, -8, 2568, 1400, true)));
        Check("maximized window on a screen without a taskbar: button stays", !Full(a, a, W(-8, -8, 2568, 1448, true)));
        Check("fullscreen video: button hides", Full(a, aw, W(0, 0, 2560, 1440)));
        Check("fullscreen on screen B while working on screen A: hides on B only",
            Full(b, b, W(100, 100, 2400, 1300), W(2560, 0, 5120, 1440)) && !Full(a, aw, W(100, 100, 2400, 1300), W(2560, 0, 5120, 1440)));
        Check("small box in front of a fullscreen game: stays hidden", Full(a, aw, W(1000, 600, 1400, 800), W(0, 0, 2560, 1440)));
        Check("normal window in front of a fullscreen one: button shows", !Full(a, aw, W(-8, -8, 2568, 1400, true), W(0, 0, 2560, 1440)));
        Check("empty desktop: button shows", !Full(a, aw));

        var size = new Size(62, 32); var tall = new Rectangle(0, 0, 1440, 2560);
        var edge = ScreenButtons.ToEdge(new Point(2572, 1407), size, b);
        Check("button spot survives a round trip", ScreenButtons.FromEdge(edge, b) == new Point(2572, 1407));
        Check("button stays on the taskbar after rotating the screen", ScreenButtons.FromEdge(edge, tall) == new Point(12, 2527));
        Check("spot saved by 1.4.1 still works", ScreenButtons.FromEdge(new Point(12, 1407), a) == new Point(12, 1407));
    }

    static Ccd.Monitor M(string name, bool headset = false) { return new Ccd.Monitor { Name = name, Headset = headset, TargetId = (uint)name.GetHashCode() }; }

    static void Safety()
    {
        var m1 = M("One"); var vr = M("VR", true); var all = new[] { m1, vr };
        Check("can't turn every screen off", Ccd.WhyUnsafe(new Ccd.Monitor[0], all) != null);
        Check("a VR headset alone doesn't count", Ccd.WhyUnsafe(new[] { vr }, all) != null);
        Check("one monitor is enough", Ccd.WhyUnsafe(new[] { m1 }, all) == null);
    }

    static void Reset() { Prefs.Confirm = false; Prefs.Light = false; Prefs.ApplyButton = true; Prefs.Startup = true; Prefs.On = new List<string>(); Prefs.Main = null; }

    static void Settings(string dir)
    {
        Prefs.Confirm = true; Prefs.Light = true; Prefs.ApplyButton = false; Prefs.Startup = false; Prefs.On = new List<string> { "A", "B" }; Prefs.Main = "A";
        Prefs.Save(); Reset();   // as in a fresh command-line process, which hasn't read the file
        try { Prefs.SaveCurrent(); } catch (Exception ex) { Console.WriteLine("      (no display information here: " + ex.Message + ")"); Prefs.Change(() => { }); }
        Reset(); Prefs.Load();
        Check("remembering the screens keeps every other setting", Prefs.Confirm && Prefs.Light && !Prefs.ApplyButton && !Prefs.Startup);

        // the command line stores a new setup while the app is running; the app then changes a setting
        File.WriteAllLines(Path.Combine(dir, "prefs.txt"), new[] { "on=C", "main=C" });
        Prefs.On = new List<string> { "A" }; Prefs.Main = "A";
        Prefs.Change(() => Prefs.Light = false);
        Reset(); Prefs.Load();
        Check("changing a setting doesn't undo a command-line switch", Prefs.On.SequenceEqual(new[] { "C" }) && Prefs.Main == "C");
        Check("no half-written file left behind", !File.Exists(Path.Combine(dir, "prefs.txt.tmp")));
    }

    static Ccd.Monitor At(string name, uint id, int x, int w) { return new Ccd.Monitor { Name = name, TargetId = id, Active = true, X = x, Y = 0, Width = w, Height = 1440 }; }

    static void Arrangement()
    {
        var saved = new List<Ccd.Monitor> { At("Left", 1, -2560, 2560), At("Middle", 2, 0, 2560), At("Right", 3, 2560, 2560) };
        var lines = Layouts.Merge(new[] { Layouts.Line(new List<Ccd.Monitor> { At("Left", 1, 0, 2560), At("Middle", 2, 2560, 2560) }) }, Layouts.Line(saved));
        var shuffled = new List<Ccd.Monitor> { At("Right", 3, 0, 2560), At("Left", 1, 2560, 2560), At("Middle", 2, 5120, 2560) };
        var at = Layouts.Find(lines, shuffled);
        Check("a shuffled arrangement is put back", at != null && at[saved[0].Key].X == -2560 && at[saved[1].Key].X == 0 && at[saved[2].Key].X == 2560);
        Check("each set of screens has its own arrangement", lines.Count == 2 && Layouts.Merge(lines, Layouts.Line(shuffled)).Count == 2);
        shuffled[0].Width = 1440;
        Check("an arrangement for other sizes isn't used", Layouts.Find(lines, shuffled) == null);
        Check("an unknown set is left alone", Layouts.Find(lines, new List<Ccd.Monitor> { At("Other", 9, 0, 100) }) == null);
    }

    static object Call(Popup p, string name, params object[] args) { return typeof(Popup).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(p, args); }
    static T Get<T>(Popup p, string name) { return (T)typeof(Popup).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(p); }

    static void GroupsAndPanel()
    {
        Groups.Load();
        Groups.Save("Work", new List<string> { "A" }, "A"); Groups.Save("Gaming", new List<string> { "A", "B" }, "B");
        Groups.Save("Office", new List<string> { "A" }, "A", "Work"); Groups.Load();
        Check("groups are saved, and a renamed one keeps its place", Groups.All.Select(g => g.Name).SequenceEqual(new[] { "Office", "Gaming" }) && Groups.Find("gaming").Main == "B");

        foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
        {
            Ui.K = scale;
            using (var p = new Popup())
            {
                var area = System.Windows.Forms.Screen.PrimaryScreen;
                using (var bmp = p.Render(area, 0, true)) Check("panel fits the screen at " + scale * 100 + "%", bmp.Height <= area.WorkingArea.Height || Get<float>(p, "k") <= 0.61f);
            }
        }
        Ui.K = 1f;
        using (var p = new Popup())
        {
            Call(p, "EditGroup", new object[] { null });
            Get<List<string>>(p, "editOn").Clear(); Get<List<string>>(p, "editOn").Add("Z");
            Get<System.Windows.Forms.TextBox>(p, "nameBox").Text = "gaming"; Call(p, "SaveEditedGroup");
            Check("a new group can't overwrite one with the same name", Groups.Find("Gaming").On.Count == 2 && Get<string>(p, "status").Contains("already"));
            Call(p, "EditGroup", Groups.Find("Gaming")); Call(p, "SaveEditedGroup");
            // a group whose main screen is main already: it still has to be set again after the other screens come on
            var mons = new List<Ccd.Monitor> { At("A", 1, 0, 2560), M("B") }; mons[0].Primary = true;
            Prefs.ApplyButton = true;   // ticks only: nothing here may reach the real screens
            typeof(Popup).GetField("mons", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(p, mons);
            Call(p, "UseGroup", new Groups.Group { Name = "G", Main = "A", On = new List<string> { "A", "B" } });
            Check("a group's main screen is set even if it was main before", Get<string>(p, "groupMain") == mons[0].Key);
            Call(p, "ToggleScreen", mons[1]);
            Check("changing the ticks by hand forgets the group's main screen", Get<string>(p, "groupMain") == null);
            Call(p, "EditGroup", Groups.Find("Gaming")); Call(p, "SaveEditedGroup");
            Check("saving an edited group under its own name works", Get<string>(p, "status") == "" && Groups.All.Count == 2);
        }
    }
}
