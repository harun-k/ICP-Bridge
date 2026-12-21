// Settings, and everything ICP Bridge does to the DCS folders in Saved Games: installing and removing the
// export script. It also reads (never writes) DCS's own ICP binding files, to warn about buttons bound twice.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// What an ICP button can be given to do. COM1, COM2 and the keypad (digits, RCL, ENTR) are not here: they tune the radios.
static class Jobs
{
    // the buttons that can be given a job, in the order the window lists them
    public static readonly int[] Buttons = { 3, 4, 5, 6, 29, 19, 20, 22, 24, 23, 25, 26, 28 };    // not RCL and ENTR: they belong to the keypad

    public static readonly string[] Ids =
    {
        "none", "swap", "guard1", "guard2", "next1", "prev1", "next2", "prev2",
        "watch", "timer", "pos", "wx", "eng", "flt", "fuel", "caut", "wake"
    };

    public static readonly string[] Titles =
    {
        "Nothing (leave it to DCS)",
        "Radio back to its earlier frequency",
        "Guard on radio 1, again to return",
        "Guard on radio 2, again to return",
        "Next saved frequency, radio 1",
        "Previous saved frequency, radio 1",
        "Next saved frequency, radio 2",
        "Previous saved frequency, radio 2",
        "Stopwatch: start, stop, clear",
        "Countdown timer",
        "Position and mark",
        "Page: wind",
        "Page: engines",
        "Page: flight (speed, altitude, G)",
        "Page: fuel (flow, time, tanks)",
        "Page: warnings (AH-64 only)",
        "Wake a blank screen"
    };

    public static string Default(int button)
    {
        switch (button)
        {
            case 3: return "swap";
            case 5: return "watch";
            case 6: return "pos";
            case 29: return "wx";
            case 23: case 25: return "wake";
            default: return "none";
        }
    }
}

// How an alert flashes: lit and dark times in milliseconds, lit first, played over and over.
// The ICP takes about 28 ms to accept a picture and its screen is slow to change, so nothing here is shorter
// than a tenth of a second; faster than that only smears.
static class Flash
{
    public static readonly string[] Ids = { "medium", "fast", "slow", "double", "triple", "steady" };
    public static readonly string[] Titles =
    {
        "Medium (3 a second)", "Fast (5 a second)", "Slow (2 a second)", "Double blink, pause", "Triple blink, pause", "No blinking"
    };
    static readonly int[][] Steps =
    {
        new[] { 170, 170 }, new[] { 100, 100 }, new[] { 250, 250 },
        new[] { 130, 130, 130, 610 }, new[] { 130, 130, 130, 130, 130, 550 }, null
    };

    // is the pattern lit now, and how many milliseconds until it changes
    static void Where(string id, DateTime now, out bool lit, out int left)
    {
        int[] steps = Steps[Math.Max(0, Array.IndexOf(Ids, id))];
        lit = true; left = 250;
        if (steps == null) return;
        int total = 0;
        foreach (int step in steps) total += step;
        int at = (int)(now.Ticks / 10000 % total), n = 0;
        while (at >= steps[n]) { at -= steps[n]; n++; }
        lit = n % 2 == 0;
        left = steps[n] - at;
    }

    public static bool Lit(string id, DateTime now) { bool lit; int left; Where(id, now, out lit, out left); return lit; }
    public static int UntilChange(string id, DateTime now) { bool lit; int left; Where(id, now, out lit, out left); return left; }
}
// A switch or key of one aircraft, put on an ICP button. The numbers are the ones the aircraft's own control
// list gives a DCS binding: the cockpit device, and the command with its value for pressing, holding and letting go.
sealed class CockpitControl
{
    public int Button;
    public string Mod = "", Title = "", Category = "";      // Mod: the aircraft's folder name in DCS, such as FA-18C
    public int Device, Down = -1, Up = -1, Pressed = -1;    // -1: the control has no such command
    public string VDown = "-", VUp = "-", VPressed = "-";   // "-": no value given

    public string Command(int command, string value, string fallback)
    {
        return "ctl " + Device + " " + command + " " + (value == "-" ? fallback : value);
    }

    public override string ToString() { return Category == "" ? Title : Title + "   [" + Category + "]"; }
}

sealed class Settings
{
    public readonly List<CockpitControl> Controls = new List<CockpitControl>();
    // button number -> job id, for every button in Jobs.Buttons
    public readonly Dictionary<int, string> Jobs = new Dictionary<int, string>();
    public bool Dump = true;
    public bool Alerts = true;      // flash the screen on a radar lock or a missile launch
    public string FlashLaunch = "slow", FlashLock = "slow";      // ids of Flash; slow is the gentle default
    // frequencies saved for the LIST button: a name and the frequency in kHz (0 = empty)
    public readonly string[] SavedNames = { "", "", "", "", "", "", "", "", "" };
    public readonly int[] SavedKhz = new int[9];
    public readonly TextStyle Text = new TextStyle();
    public bool FirstRun;

    static string FilePath { get { return Path.Combine(Store.Folder, "IcpBridge.settings.txt"); } }

    // lines the file may hold from earlier versions are skipped
    public static Settings Load()
    {
        var s = new Settings();
        foreach (int button in global::Jobs.Buttons) s.Jobs[button] = global::Jobs.Default(button);
        if (!File.Exists(FilePath)) { s.FirstRun = true; return s; }
        try
        {
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim(), value = line.Substring(eq + 1).Trim();
                int number;
                int.TryParse(value, out number);
                if (key == "dump") s.Dump = value == "1";
                else if (key == "alerts") s.Alerts = value == "1";
                else if (key == "flashlaunch") { if (Array.IndexOf(Flash.Ids, value) >= 0) s.FlashLaunch = value; }
                else if (key == "flashlock") { if (Array.IndexOf(Flash.Ids, value) >= 0) s.FlashLock = value; }
                else if (key == "font") s.Text.Font = value == Screen.BuiltIn ? Screen.BuiltIn : Screen.Ded;     // earlier versions had Windows fonts too
                else if (key == "fontsize") s.Text.Size = Math.Min(11, Math.Max(7, number));
                else if (key == "bold") s.Text.Bold = value == "1";

                else if (key == "columns") s.Text.Columns = number == 25 ? 25 : 24;
                else if (key == "nudgex") s.Text.NudgeX = number;
                else if (key == "nudgey") s.Text.NudgeY = number;
                else if (key == "margin") s.Text.Margin = Math.Min(Screen.MaxMargin, Math.Max(0, number));
                else if (key.StartsWith("ctl"))
                {
                    // ctl<button>|<aircraft folder>=device|down|value|up|value|pressed|value|name
                    string[] k = key.Substring(3).Split('|'), v = value.Split(new[] { '|' }, 8);
                    var c = new CockpitControl();
                    if (k.Length == 2 && v.Length == 8 && int.TryParse(k[0], out c.Button) && int.TryParse(v[0], out c.Device)
                        && int.TryParse(v[1], out c.Down) && int.TryParse(v[3], out c.Up) && int.TryParse(v[5], out c.Pressed))
                    {
                        c.Mod = k[1]; c.VDown = v[2]; c.VUp = v[4]; c.VPressed = v[6]; c.Title = v[7];
                        s.Controls.Add(c);
                    }
                }
                else if (key.StartsWith("job"))
                {
                    int button;
                    if (int.TryParse(key.Substring(3), out button) && s.Jobs.ContainsKey(button) && Array.IndexOf(global::Jobs.Ids, value) >= 0) s.Jobs[button] = value;
                }
                else if (key.StartsWith("saved") && key.Length == 6 && key[5] >= '1' && key[5] <= '9')
                {
                    int bar = value.LastIndexOf('|'), khz;
                    if (bar >= 0 && int.TryParse(value.Substring(bar + 1), out khz))
                    {
                        s.SavedNames[key[5] - '1'] = value.Substring(0, bar);
                        s.SavedKhz[key[5] - '1'] = khz;
                    }
                }
            }
        }
        catch (Exception e) { Log.Write("Settings: " + e.Message); }
        return s;
    }

    public void Save()
    {
        var lines = new List<string>();
        lines.Add("dump=" + (Dump ? "1" : "0"));
        lines.Add("alerts=" + (Alerts ? "1" : "0"));
        lines.Add("flashlaunch=" + FlashLaunch);
        lines.Add("flashlock=" + FlashLock);
        lines.Add("font=" + Text.Font);
        lines.Add("fontsize=" + Text.Size);
        lines.Add("bold=" + (Text.Bold ? "1" : "0"));

        lines.Add("columns=" + Text.Columns);
        lines.Add("nudgex=" + Text.NudgeX);
        lines.Add("nudgey=" + Text.NudgeY);
        lines.Add("margin=" + Text.Margin);
        for (int i = 0; i < 9; i++) if (SavedKhz[i] > 0) lines.Add("saved" + (i + 1) + "=" + SavedNames[i] + "|" + SavedKhz[i]);
        foreach (int button in global::Jobs.Buttons) lines.Add("job" + button + "=" + Jobs[button]);
        foreach (CockpitControl c in Controls)
            lines.Add("ctl" + c.Button + "|" + c.Mod + "=" + c.Device + "|" + c.Down + "|" + c.VDown + "|" + c.Up + "|" + c.VUp + "|" + c.Pressed + "|" + c.VPressed + "|" + c.Title);
        try { File.WriteAllLines(FilePath, lines); } catch (Exception e) { Log.Write("Settings: " + e.Message); }
    }
}

static class Dcs
{
    // ---- the aircraft's own control lists, read from the DCS folder (never written) ----------

    public static volatile string SeenRoot;     // the DCS folder as the running game reported it

    static string Luae(string root)
    {
        foreach (string bin in new[] { "bin", "bin-mt" })
        {
            string path = Path.Combine(root, bin, "luae.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    // where DCS is installed, or null
    public static string InstallFolder()
    {
        var tries = new List<string>();
        if (!string.IsNullOrEmpty(SeenRoot)) tries.Add(SeenRoot);
        foreach (string key in new[] { "DCS World", "DCS World OpenBeta" })
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Eagle Dynamics\" + key))
                {
                    string path = k == null ? null : k.GetValue("Path") as string;
                    if (!string.IsNullOrEmpty(path)) tries.Add(path);
                }
            }
            catch { }
        }
        tries.Add(@"C:\Program Files\Eagle Dynamics\DCS World");
        tries.Add(@"C:\Program Files (x86)\Steam\steamapps\common\DCSWorld");
        foreach (string root in tries)
        {
            try { if (Directory.Exists(Path.Combine(root, "Mods", "aircraft")) && Luae(root) != null) return root; } catch { }
        }
        return null;
    }

    // every aircraft with a control list: { folder name, list name }. The F-16 is left out; ICP Bridge stays out of it.
    public static List<string[]> Profiles(string root)
    {
        var found = new List<string[]>();
        try
        {
            foreach (string mod in Directory.GetDirectories(Path.Combine(root, "Mods", "aircraft")))
            {
                if (Path.GetFileName(mod).StartsWith("F-16C", StringComparison.OrdinalIgnoreCase)) continue;
                string input = Path.Combine(mod, "Input");
                if (!Directory.Exists(input)) continue;
                foreach (string profile in Directory.GetDirectories(input))
                    if (File.Exists(Path.Combine(profile, "joystick", "default.lua")))
                        found.Add(new[] { Path.GetFileName(mod), Path.GetFileName(profile) });
            }
        }
        catch (Exception e) { Log.Write("Control lists: " + e.Message); }
        return found;
    }

    // the controls of one aircraft, read by DCS's own Lua from its control list
    public static List<CockpitControl> Controls(string root, string mod, string profile, out string error)
    {
        var list = new List<CockpitControl>();
        error = null;
        try
        {
            string lister = Path.Combine(Store.Folder, "ControlList.lua");
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ControlList.lua"))
            using (var reader = new StreamReader(stream))
                File.WriteAllText(lister, reader.ReadToEnd());
            var start = new ProcessStartInfo(Luae(root), "\"" + lister + "\" \"Mods/aircraft/" + mod + "/Input/" + profile + "/joystick/\"");
            start.WorkingDirectory = root;
            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.CreateNoWindow = true;
            start.StandardOutputEncoding = Encoding.UTF8;
            string output;
            using (Process process = Process.Start(start))
            {
                output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(20000);
            }
            foreach (string line in output.Replace("\r", "").Split('\n'))
            {
                if (line.StartsWith("ERROR ")) { error = line.Substring(6); continue; }
                string[] p = line.Split('\t');
                if (p.Length != 9) continue;
                var c = new CockpitControl { Mod = mod, Title = p[0], Category = p[1], VDown = p[4], VUp = p[6], VPressed = p[8] };
                int.TryParse(p[2], out c.Device);
                if (!int.TryParse(p[3], out c.Down)) c.Down = -1;
                if (!int.TryParse(p[5], out c.Up)) c.Up = -1;
                if (!int.TryParse(p[7], out c.Pressed)) c.Pressed = -1;
                list.Add(c);
            }
            list.Sort(delegate(CockpitControl a, CockpitControl b)
            {
                int byCategory = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
                return byCategory != 0 ? byCategory : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });
            if (list.Count == 0 && error == null) error = "DCS gave no controls for this aircraft.";
        }
        catch (Exception e) { error = e.Message; }
        if (error != null) Log.Write("Control list of " + mod + ": " + error);
        return list;
    }

    static string Plain(string text)
    {
        var plain = new StringBuilder();
        foreach (char c in text ?? "") if (char.IsLetterOrDigit(c)) plain.Append(char.ToUpperInvariant(c));
        return plain.ToString();
    }

    // is the aircraft DCS says you fly (FA-18C_hornet) the one in this folder (FA-18C)?
    public static bool Matches(string mod, string aircraft)
    {
        string a = Plain(mod), b = Plain(aircraft);
        return a.Length > 2 && b.Length > 2 && (b.StartsWith(a) || a.StartsWith(b));
    }

    const string ExportLine = "pcall(function() dofile(require('lfs').writedir()..[[Scripts\\IcpBridge\\IcpBridgeExport.lua]]) end)";
    static readonly Encoding Latin = Encoding.GetEncoding(28591);
    static readonly Encoding Utf8 = new UTF8Encoding(false);

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    public static bool Running { get { return Process.GetProcessesByName("DCS").Length > 0; } }

    // ---- folders -------------------------------------------------------------------------

    static string SavedGames()
    {
        IntPtr pointer;
        if (SHGetKnownFolderPath(new Guid("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"), 0, IntPtr.Zero, out pointer) == 0)
        {
            string path = Marshal.PtrToStringUni(pointer);
            Marshal.FreeCoTaskMem(pointer);
            return path;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
    }

    // the DCS folders in Saved Games (DCS, DCS.openbeta, ...): the ones that hold a Config folder
    public static List<string> UserFolders()
    {
        var found = new List<string>();
        try
        {
            foreach (string dir in Directory.GetDirectories(SavedGames(), "DCS*"))
                if (Directory.Exists(Path.Combine(dir, "Config"))) found.Add(dir);
        }
        catch { }
        return found;
    }

    // ---- export script -------------------------------------------------------------------

    static string ScriptFolder(string userFolder) { return Path.Combine(userFolder, @"Scripts\IcpBridge"); }
    static string ExportFile(string userFolder) { return Path.Combine(userFolder, @"Scripts\Export.lua"); }

    static string EmbeddedScript()
    {
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("IcpBridgeExport.lua"))
        using (var reader = new StreamReader(stream, Utf8))
            return reader.ReadToEnd();
    }

    public static bool IsInstalled(string userFolder)
    {
        try
        {
            return File.Exists(Path.Combine(ScriptFolder(userFolder), "IcpBridgeExport.lua"))
                && File.Exists(ExportFile(userFolder))
                && File.ReadAllText(ExportFile(userFolder), Latin).Contains("IcpBridgeExport.lua");
        }
        catch { return false; }
    }

    public static string Install(string userFolder, Settings settings)
    {
        Directory.CreateDirectory(ScriptFolder(userFolder));
        File.WriteAllText(Path.Combine(ScriptFolder(userFolder), "IcpBridgeExport.lua"), EmbeddedScript(), Utf8);
        WriteConfig(userFolder, settings);

        string export = ExportFile(userFolder);
        string text = File.Exists(export) ? File.ReadAllText(export, Latin) : "";
        if (!text.Contains("IcpBridgeExport.lua"))
        {
            if (File.Exists(export) && !File.Exists(export + ".before-icpbridge.bak")) File.Copy(export, export + ".before-icpbridge.bak");
            if (text.Length > 0 && !text.EndsWith("\n")) text += "\r\n";
            text += "\r\n" + ExportLine + "\r\n";
            File.WriteAllText(export, text, Latin);
        }
        Log.Write("Installed export script in " + userFolder);
        return "Installed." + (Running ? " Restart the mission for it to load." : "");
    }

    public static string Remove(string userFolder)
    {
        string export = ExportFile(userFolder);
        if (File.Exists(export))
        {
            var kept = new List<string>();
            foreach (string line in File.ReadAllText(export, Latin).Replace("\r\n", "\n").Split('\n'))
                if (!line.Contains("IcpBridgeExport.lua")) kept.Add(line);
            while (kept.Count > 0 && kept[kept.Count - 1].Trim() == "") kept.RemoveAt(kept.Count - 1);
            File.WriteAllText(export, string.Join("\r\n", kept) + "\r\n", Latin);
        }
        if (Directory.Exists(ScriptFolder(userFolder))) Directory.Delete(ScriptFolder(userFolder), true);
        Log.Write("Removed export script from " + userFolder);
        return "Removed.";
    }

    static void WriteConfig(string userFolder, Settings settings)
    {
        string text = "-- written by ICP Bridge, change these in the app\r\nreturn {\r\n"
            + "  cols = " + settings.Text.Columns + ",\r\n"
            + "  dump = " + (settings.Dump ? "true" : "false") + ",\r\n}\r\n";
        File.WriteAllText(Path.Combine(ScriptFolder(userFolder), "config.lua"), text, Utf8);
    }

    // after a settings change, and at start: bring every installed copy up to date
    public static void Refresh(Settings settings)
    {
        foreach (string folder in UserFolders())
        {
            if (!IsInstalled(folder)) continue;
            try
            {
                string script = Path.Combine(ScriptFolder(folder), "IcpBridgeExport.lua");
                string wanted = EmbeddedScript();
                if (File.ReadAllText(script, Utf8) != wanted)
                {
                    File.WriteAllText(script, wanted, Utf8);
                    Log.Write("Updated export script in " + folder);
                }
                WriteConfig(folder, settings);
            }
            catch (Exception e) { Log.Write("Refresh " + folder + ": " + e.Message); }
        }
    }

    // ---- the ICP's buttons ---------------------------------------------------------------

    // keypad buttons as DCS numbers them, by the digit printed on them
    static readonly int[] Digit = { 18, 7, 8, 9, 11, 12, 13, 15, 16, 17 };

    // keypad button to its digit, or -1
    public static int DigitOf(int button) { return Array.IndexOf(Digit, button); }

    public static string ButtonLabel(int button)
    {
        switch (button)
        {
            case 1: return "COM1"; case 2: return "COM2"; case 3: return "IFF"; case 4: return "LIST"; case 5: return "A-A"; case 6: return "A-G";
            case 10: return "RCL"; case 14: return "ENTR"; case 29: return "WX";
            case 19: return "INC"; case 20: return "DEC"; case 22: return "UP"; case 24: return "DOWN";
            case 23: return "SEQ"; case 25: return "RTN"; case 26: return "DRIFT C/O"; case 28: return "WARN RESET";
        }
        int digit = DigitOf(button);
        return digit >= 0 ? digit.ToString() : "button " + button;
    }

    // the buttons ICP Bridge acts on itself: the ones that tune the radios, and every button given a job
    static bool UsedByBridge(int button, Settings settings)
    {
        if (button == 1 || button == 2 || button == 4 || button == 10 || button == 14 || DigitOf(button) >= 0) return true;
        string job;
        return settings.Jobs.TryGetValue(button, out job) && job != "none" && job != "wake";
    }

    // ICP buttons bound in DCS that ICP Bridge also uses, per aircraft: such a press does two things.
    // Read from the binding files DCS keeps in Saved Games; nothing is changed. One line per aircraft, none = no clash.
    public static List<string> Clashes(string userFolder, Settings settings)
    {
        var lines = new List<string>();
        try
        {
            string input = Path.Combine(userFolder, @"Config\Input");
            if (!Directory.Exists(input)) return lines;
            var key = new Regex("\\[\"key\"\\] = \"JOY_BTN(\\d+)\"");
            foreach (string profile in Directory.GetDirectories(input))
            {
                string name = Path.GetFileName(profile);
                if (name.StartsWith("F-16C")) continue;     // ICP Bridge leaves the F-16 alone
                string joystick = Path.Combine(profile, "joystick");
                if (!Directory.Exists(joystick)) continue;
                var found = new SortedDictionary<int, bool>();
                foreach (string file in Directory.GetFiles(joystick, "*ICP*{*}.diff.lua"))
                {
                    // only keys in "added" lists count: "removed" ones are bindings that were taken away
                    bool added = false;
                    foreach (string line in File.ReadAllText(file, Latin).Replace("\r\n", "\n").Split('\n'))
                    {
                        if (line.Contains("[\"added\"]")) added = true;
                        else if (line.Contains("[\"removed\"]") || line.Contains("[\"changed\"]") || line.Contains("[\"name\"]")) added = false;
                        Match m = key.Match(line);
                        if (m.Success && added && UsedByBridge(int.Parse(m.Groups[1].Value), settings)) found[int.Parse(m.Groups[1].Value)] = true;
                    }
                }
                if (found.Count == 0) continue;
                var labels = new List<string>();
                foreach (int button in found.Keys) labels.Add(ButtonLabel(button));
                lines.Add(name + ": " + string.Join(", ", labels.ToArray()));
            }
        }
        catch (Exception e) { Log.Write("Binding check: " + e.Message); }
        return lines;
    }

    // ---- start with Windows --------------------------------------------------------------

    // a shortcut in the Startup folder
    static string StartupLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ICP Bridge.lnk"); } }

    public static bool StartsWithWindows
    {
        get { return File.Exists(StartupLink); }
        set
        {
            try
            {
                if (!value) { File.Delete(StartupLink); return; }
                string exe = Assembly.GetExecutingAssembly().Location;
                Type type = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(type);
                object link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { StartupLink });
                Type linkType = link.GetType();
                linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { exe });
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { Path.GetDirectoryName(exe) });
                linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            catch (Exception e) { Log.Write("Start with Windows: " + e.Message); }
        }
    }
}
