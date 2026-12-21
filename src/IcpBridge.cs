// ICP Bridge: draws text sent by a DCS export script on the WinWing ICP's DED screen.
// Built with the Windows C# compiler (C# 5, .NET Framework 4), no other dependencies.
// Display protocol (200x65 1-bit frame, HID report 0xF0) as documented by the MIT-licensed
// projects DedSharp (Byron Roosa) and winctrl-icp-info (paladin2005).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("ICP Bridge")]
[assembly: AssemblyProduct("ICP Bridge")]
[assembly: AssemblyVersion("0.15.0.0")]
[assembly: AssemblyFileVersion("0.15.0.0")]

// Where ICP Bridge keeps its settings and its log: next to the exe, or, when that folder cannot be written to
// (the exe was put in Program Files, say), in AppData\Roaming\ICP Bridge.
static class Store
{
    static string _folder;

    public static string Folder
    {
        get
        {
            if (_folder != null) return _folder;
            string beside = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            try
            {
                string probe = Path.Combine(beside, "IcpBridge.write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return _folder = beside;
            }
            catch { }
            try
            {
                string roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ICP Bridge");
                Directory.CreateDirectory(roaming);
                return _folder = roaming;
            }
            catch { return _folder = beside; }
        }
    }
}

static class Log
{
    static readonly object Gate = new object();
    static string _path;

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                if (_path == null)
                {
                    _path = Path.Combine(Store.Folder, "IcpBridge.log");
                    if (File.Exists(_path) && new FileInfo(_path).Length > 200000) File.Delete(_path);
                }
                File.AppendAllText(_path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine);
            }
        }
        catch { }
    }
}

// ---------------------------------------------------------------------------------------------
// The ICP as a USB HID device
// ---------------------------------------------------------------------------------------------
sealed class IcpDevice : IDisposable
{
    public const ushort VendorId = 0x4098;
    public const ushort ProductId = 0xBF06;
    public const int Width = 200, Height = 65, RowBytes = 25, FrameBytes = RowBytes * Height;
    const int ReportLength = 64, PayloadLength = 60, HeaderLength = 17, PrefixLength = 4;

    [StructLayout(LayoutKind.Sequential)]
    struct InterfaceData { public int Size; public Guid ClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    struct HidCaps
    {
        public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort A, B, C, D, E, F, G, H, I, J;
    }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, IntPtr detail, uint size, out uint required, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint count, out uint written, IntPtr overlapped);

    readonly SafeFileHandle _handle;
    byte _sequence = 1;

    IcpDevice(SafeFileHandle handle) { _handle = handle; }

    static List<string> FindPaths()
    {
        var paths = new List<string>();
        Guid guid;
        HidD_GetHidGuid(out guid);
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x12); // present + device interface
        if (set == new IntPtr(-1)) return paths;
        try
        {
            string wanted = string.Format("vid_{0:x4}&pid_{1:x4}", VendorId, ProductId);
            for (uint index = 0; ; index++)
            {
                var data = new InterfaceData();
                data.Size = Marshal.SizeOf(typeof(InterfaceData));
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref data)) break;
                uint required;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0) continue;
                IntPtr buffer = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, buffer, required, out required, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringUni(new IntPtr(buffer.ToInt64() + 4));
                        if (path != null && path.ToLowerInvariant().Contains(wanted)) paths.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }

    public static IcpDevice TryOpen(out string message)
    {
        List<string> paths = FindPaths();
        if (paths.Count == 0) { message = "ICP not found (USB 4098:BF06)"; return null; }
        foreach (string path in paths)
        {
            int outputLength = 0;
            using (SafeFileHandle probe = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (probe.IsInvalid) continue;
                IntPtr parsed;
                if (!HidD_GetPreparsedData(probe, out parsed)) continue;
                HidCaps caps;
                HidP_GetCaps(parsed, out caps);
                HidD_FreePreparsedData(parsed);
                outputLength = caps.OutputLength;
            }
            if (outputLength != ReportLength) continue;
            SafeFileHandle handle = CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                message = "Could not open the ICP (Windows error " + Marshal.GetLastWin32Error() + ")";
                return null;
            }
            var device = new IcpDevice(handle);
            if (!device.Init(out message)) { device.Dispose(); return null; }
            message = "ICP connected";
            return device;
        }
        message = "ICP found, but not its display interface";
        return null;
    }

    DateTime _lastInit = DateTime.MinValue;
    public static volatile bool InitWanted;

    // Starts a fresh conversation with the screen. It blanks the screen for a moment, so it cannot be sent all the time
    // (once a second flickers badly). SimAppPro also writes to the ICP while DCS runs, and the screen may then stop taking
    // our frames; so it is sent again when a mission starts, the aircraft changes, or a page button is pressed.
    bool Init(out string error)
    {
        var init = new byte[ReportLength];
        init[0] = 0xF0; init[1] = 0x02; init[3] = 1;
        if (!WriteReport(init, out error)) return false;
        _sequence = 1;
        _lastInit = DateTime.UtcNow;
        return true;
    }

    bool WriteReport(byte[] report, out string error)
    {
        uint written;
        if (WriteFile(_handle, report, (uint)report.Length, out written, IntPtr.Zero)) { error = null; return true; }
        error = "Writing to the ICP failed (Windows error " + Marshal.GetLastWin32Error() + ")";
        return false;
    }

    static void WriteHeader(byte[] target, int offset, uint command, int dataLength)
    {
        BitConverter.GetBytes((uint)ProductId).CopyTo(target, offset);
        BitConverter.GetBytes(command).CopyTo(target, offset + 4);
        BitConverter.GetBytes((uint)0xFFFF).CopyTo(target, offset + 8);
        BitConverter.GetBytes((uint)dataLength).CopyTo(target, offset + 13);
    }

    // frame: FrameBytes bytes, pixel (x, y) = bit (x & 7) of byte y * 25 + (x >> 3)
    public bool SendFrame(byte[] frame, out string error)
    {
        if (InitWanted && (DateTime.UtcNow - _lastInit).TotalSeconds > 1)
        {
            InitWanted = false;
            if (!Init(out error)) return false;
        }
        var commands = new byte[HeaderLength + PrefixLength + FrameBytes + HeaderLength + 1];
        WriteHeader(commands, 0, 0x102, PrefixLength + FrameBytes);          // write display memory
        Buffer.BlockCopy(frame, 0, commands, HeaderLength + PrefixLength, FrameBytes);
        WriteHeader(commands, HeaderLength + PrefixLength + FrameBytes, 0x103, 1); // refresh
        var report = new byte[ReportLength];
        for (int offset = 0; offset < commands.Length; offset += PayloadLength)
        {
            int length = Math.Min(PayloadLength, commands.Length - offset);
            Array.Clear(report, 0, ReportLength);
            report[0] = 0xF0;
            report[2] = _sequence++;
            report[3] = (byte)length;
            Buffer.BlockCopy(commands, offset, report, 4, length);
            if (!WriteReport(report, out error)) return false;
        }
        error = null;
        return true;
    }

    public void Dispose() { _handle.Dispose(); }

    // ---- buttons: blocks until the ICP reports a change, then returns the buttons that are down ----

    [DllImport("hid.dll")] static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usages, ref uint count, IntPtr parsed, byte[] report, uint reportLength);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, uint count, out uint read, IntPtr overlapped);

    public sealed class Buttons : IDisposable
    {
        readonly SafeFileHandle _input;
        readonly IntPtr _parsed;
        readonly byte[] _report;
        readonly ushort[] _usages = new ushort[128];

        Buttons(SafeFileHandle input, IntPtr parsed, int length) { _input = input; _parsed = parsed; _report = new byte[length]; }

        public static Buttons TryOpen()
        {
            foreach (string path in FindPaths())
            {
                SafeFileHandle handle = CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) continue;
                IntPtr parsed;
                if (!HidD_GetPreparsedData(handle, out parsed)) { handle.Dispose(); continue; }
                HidCaps caps;
                HidP_GetCaps(parsed, out caps);
                if (caps.UsagePage == 1 && (caps.Usage == 4 || caps.Usage == 5) && caps.InputLength > 0)
                    return new Buttons(handle, parsed, caps.InputLength);
                HidD_FreePreparsedData(parsed);
                handle.Dispose();
            }
            return null;
        }

        // null when the device is gone
        public static readonly HashSet<int> Unreadable = new HashSet<int>();   // a report that says nothing about the buttons

        public HashSet<int> Read()
        {
            uint read;
            if (!ReadFile(_input, _report, (uint)_report.Length, out read, IntPtr.Zero) || read == 0) return null;
            uint count = (uint)_usages.Length;
            var down = new HashSet<int>();
            if (HidP_GetUsages(0, 9, 0, _usages, ref count, _parsed, _report, read) != 0x00110000) return Unreadable;
            for (int i = 0; i < count; i++) down.Add(_usages[i]);
            return down;
        }

        public void Dispose() { HidD_FreePreparsedData(_parsed); _input.Dispose(); }
    }
}

// ---------------------------------------------------------------------------------------------
// 5 rows x 24 columns of text, drawn into the 200x65 frame
// ---------------------------------------------------------------------------------------------
sealed class TextStyle
{
    public string Font = Screen.Ded;
    public int Size = 9;        // letter height in pixels of the dot matrix, 7 to 11 (the F-16 DED font has one size)
    public bool Bold = true;

    public int Columns = 24;    // letters per line: 24, or 25 as SimAppPro lays out the F-16 DED
    public int Margin = 3;      // pixels kept empty along every edge of the screen (0 to Screen.MaxMargin)
    public int NudgeX, NudgeY;  // moves the letters inside their cells; they stop at the cell's edge
}

sealed class Screen
{
    public const int MaxRows = 8;       // lines a Screen can hold
    const int Lines = 5;                // lines drawn: the DCS script sends five
    public const int MaxMargin = 5;     // a wider empty edge leaves too little height for the F-16 letters

    sealed class Layout
    {
        public int Rows, CellHeight, Top, Version, Columns, CellWidth, Left;
        public bool[][,] Glyphs;
    }

    // The built-in font: 5 x 7 dots per character, codes 32 to 126, five column bytes each (lowest bit = top dot).
    public const string BuiltIn = "Dot matrix (built in)";
    const string Dots =
        "0000000000" + "00005F0000" + "0007000700" + "147F147F14" + "242A7F2A12" + "2313086462" + "3649552250" + "0005030000" +
        "001C224100" + "0041221C00" + "14083E0814" + "08083E0808" + "0050300000" + "0808080808" + "0060600000" + "2010080402" +
        "3E5149453E" + "00427F4000" + "4261514946" + "2141454B31" + "1814127F10" + "2745454539" + "3C4A494930" + "0171090503" +
        "3649494936" + "064949291E" + "0036360000" + "0056360000" + "0814224100" + "1414141414" + "0041221408" + "0201510906" +
        "324979413E" + "7E1111117E" + "7F49494936" + "3E41414122" + "7F4141221C" + "7F49494941" + "7F09090901" + "3E4149497A" +
        "7F0808087F" + "00417F4100" + "2040413F01" + "7F08142241" + "7F40404040" + "7F020C027F" + "7F0408107F" + "3E4141413E" +
        "7F09090906" + "3E4151215E" + "7F09192946" + "4649494931" + "01017F0101" + "3F4040403F" + "1F2040201F" + "3F4038403F" +
        "6314081463" + "0708700807" + "6151494543" + "007F414100" + "0204081020" + "0041417F00" + "0402010204" + "4040404040" +
        "0001020400" + "2054545478" + "7F48444438" + "3844444420" + "384444487F" + "3854545418" + "087E090102" + "0C5252523E" +
        "7F08040478" + "00447D4000" + "2040443D00" + "7F10284400" + "00417F4000" + "7C04180478" + "7C08040478" + "3844444438" +
        "7C14141408" + "081414187C" + "7C08040408" + "4854545420" + "043F444020" + "3C4040207C" + "1C2040201C" + "3C4030403C" +
        "4428102844" + "0C5050503C" + "4464544C44" + "0008364100" + "00007F0000" + "0041360800" + "0804081008";
    const string DegreeDots = "0006090906";

    // the built-in font, stretched to the wanted height (7 to 13 dots); bold strikes every dot twice, one to the right
    static bool[,] DotGlyph(string columns, int height, bool bold, int size, int origin)
    {
        var ink = new bool[size, size];
        for (int x = 0; x < 5; x++)
        {
            int bits = Convert.ToInt32(columns.Substring(x * 2, 2), 16);
            for (int y = 0; y < height; y++)
            {
                if ((bits & (1 << (y * 7 / height))) == 0) continue;
                ink[origin + x, origin + y] = true;
                if (bold) ink[origin + x + 1, origin + y] = true;
            }
        }
        return ink;
    }

    // The F-16 DED font: the very letters SimAppPro draws on the ICP in the F-16, 6 x 9 dots each, read from the
    // font picture in the SimAppPro install on this PC (it is WinWing's, so it is not shipped with ICP Bridge).
    // The letters are used exactly as they are: reshaped or shrunk versions all looked wrong on the screen.
    public const string Ded = "F-16 DED (from SimAppPro)";

    // the letters in the order they sit in the font picture
    const string DedOrder = "ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890\u0001()<>[]+-*/=\u00B0|\u0002\u0003.,!?:;&_'\"%#@";
    static bool[][,] _ded;
    static bool _dedTried;

    public static bool DedAvailable { get { return DedGlyphs() != null; } }

    static string DedFile()
    {
        var folders = new List<string>();
        try
        {
            foreach (System.Diagnostics.Process process in System.Diagnostics.Process.GetProcessesByName("SimAppPro"))
                try { folders.Add(Path.GetDirectoryName(process.MainModule.FileName)); } catch { }
        }
        catch { }
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "SimAppPro"));
        folders.Add(Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? "", "SimAppPro"));
        foreach (string folder in folders)
        {
            string file = Path.Combine(folder, @"resources\app.asar.unpacked\config\ICP\ICP_font_0.png");
            if (File.Exists(file)) return file;
        }
        return null;
    }

    // by character code; null when SimAppPro's font picture is not there
    static bool[][,] DedGlyphs()
    {
        if (_dedTried) return _ded;
        _dedTried = true;
        try
        {
            string file = DedFile();
            if (file == null) return null;
            var glyphs = new bool[256][,];
            using (var atlas = new Bitmap(file))
            {
                if (atlas.Width < 512 || atlas.Height < 468) return null;
                for (int index = 0; index < DedOrder.Length; index++)
                {
                    // the picture is a grid of 64 x 52 cells; a dot is 2 x 2 pixels, one every 4, starting at (21, 9)
                    int left = index % 8 * 64 + 21, top = index / 8 * 52 + 9;
                    var glyph = new bool[6, 9];
                    for (int y = 0; y < 9; y++)
                        for (int x = 0; x < 6; x++)
                        {
                            Color pixel = atlas.GetPixel(left + x * 4, top + y * 4);
                            glyph[x, y] = pixel.A > 128 && pixel.R + pixel.G + pixel.B > 380;
                        }
                    char code = DedOrder[index];
                    glyphs[code] = glyph;
                    if (code >= 'A' && code <= 'Z') glyphs[code + 32] = glyph;      // it has capitals only
                }
            }
            _ded = glyphs;
        }
        catch (Exception e) { Log.Write("F-16 DED font: " + e.Message); }
        return _ded;
    }

    static volatile Layout _layout;
    static int _version;

    static Layout Current
    {
        get
        {
            if (_layout == null) SetStyle(new TextStyle());
            return _layout;
        }
    }

    public static int Rows { get { return Current.Rows; } }
    public static int Columns { get { return Current.Columns; } }

    public readonly string[] Text = new string[MaxRows];
    public readonly string[] Mask = new string[MaxRows];
    public string[] Big;            // when set, the screen is only these lines, in large letters, centred

    public Screen() { for (int i = 0; i < MaxRows; i++) { Text[i] = ""; Mask[i] = ""; } }

    public static Screen Of(params string[] lines)
    {
        var screen = new Screen();
        for (int i = 0; i < MaxRows && i < lines.Length; i++) screen.Text[i] = lines[i];
        return screen;
    }

    // everything that decides what the screen looks like; two screens with the same key draw the same
    public string Key()
    {
        return Current.Version + "\n" + string.Join("\n", Text) + "\n\n" + string.Join("\n", Mask)
            + (Big == null ? "" : "\n\nBIG " + string.Join("\n", Big));
    }

    // The banner: every line is put in the middle by its own width, so lines of different lengths sit exactly
    // above each other.
    // It is drawn in the built-in 5 x 7 dot letters at twice their size (10 x 14), a little smaller than the
    // screen's own letters doubled. Only the letters are ever lit: lighting the whole screen behind them made
    // horizontal lines on the ICP's display, so the banner blinks on and off instead.
    void RenderBig(byte[] frame, Layout layout)
    {
        const int scale = 2, pitch = 6 * scale, height = 7 * scale, gap = 6;
        int count = Big.Length;
        int top = (IcpDevice.Height - (count * height + (count - 1) * gap)) / 2;
        for (int n = 0; n < count; n++)
        {
            string text = Big[n] ?? "";
            int left = (IcpDevice.Width - (text.Length * pitch - scale)) / 2;
            for (int c = 0; c < text.Length; c++)
            {
                int code = text[c];
                if (code < 32 || code > 126) code = '?';
                for (int column = 0; column < 5; column++)
                {
                    int bits = Convert.ToInt32(Dots.Substring((code - 32) * 10 + column * 2, 2), 16);
                    for (int row = 0; row < 7; row++)
                    {
                        if ((bits & (1 << row)) == 0) continue;
                        for (int dy = 0; dy < scale; dy++)
                            for (int dx = 0; dx < scale; dx++)
                            {
                                int px = left + c * pitch + column * scale + dx, py = top + n * (height + gap) + row * scale + dy;
                                if (px >= 0 && py >= 0 && px < IcpDevice.Width && py < IcpDevice.Height)
                                    frame[py * IcpDevice.RowBytes + (px >> 3)] |= (byte)(1 << (px & 7));
                            }
                    }
                }
            }
        }
    }
    // Draws every character once in the chosen font, then places the letters in the middle of their cells.
    public static void SetStyle(TextStyle style)
    {
        const int size = 64, origin = 16;
        int rows = Lines;
        int margin = Math.Min(MaxMargin, Math.Max(0, style.Margin));
        int cellHeight = (IcpDevice.Height - 2 * margin) / rows;
        int Columns = style.Columns == 25 ? 25 : 24, CellWidth = (IcpDevice.Width - 2 * margin) / Columns;
        var raw = new bool[256][,];
        int minX, maxX, minY, maxY;
        // two kinds of lettering only: the F-16's own, and the built-in dot matrix for a PC without SimAppPro
        bool[][,] ded = style.Font == BuiltIn ? null : DedGlyphs();
        if (ded != null)
        {
            for (int code = 32; code < 256; code++)
            {
                if (ded[code] == null) continue;
                var ink = new bool[size, size];
                bool[,] letter = ded[code];
                for (int y = 0; y < 9; y++) for (int x = 0; x < 6; x++) ink[origin + x, origin + y] = letter[x, y];
                raw[code] = ink;
            }
            // SimAppPro draws a letter's cell at (column * 8, line * 13 + 1) and the letter sits 1 right and 2 down in it.
            // That is one row lower than plain centring, so the box is given two rows more at the top. With 25 letters
            // per line and no empty edge every dot then lands exactly where SimAppPro puts it in the F-16.
            minX = origin; maxX = origin + 5; minY = origin - 2; maxY = origin + 8;
        }
        else
        {
            // asked for the F-16 letters but SimAppPro is not on this PC: the dot matrix at the same 6 x 9 size
            bool wanted = style.Font == BuiltIn;
            bool bold = wanted ? style.Bold : true;
            int height = Math.Min(cellHeight - 1, Math.Max(7, wanted ? style.Size : 9));   // always one dark row between lines
            for (int code = 32; code < 127; code++) raw[code] = DotGlyph(Dots.Substring((code - 32) * 10, 10), height, bold, size, origin);
            raw[176] = DotGlyph(DegreeDots, height, bold, size, origin);
            minX = origin; maxX = origin + (bold ? 5 : 4); minY = origin; maxY = origin + height - 1;
        }
        int shiftX = (int)Math.Floor((CellWidth - (maxX - minX + 1)) / 2.0) - minX + style.NudgeX;
        int shiftY = (int)Math.Floor((cellHeight - (maxY - minY + 1)) / 2.0) - minY + style.NudgeY;
        // a letter never leaves its cell, however far it is moved (one too big for the cell keeps its top left corner)
        int inkTop = ded != null ? origin : minY;
        shiftX = Math.Max(-minX, Math.Min(CellWidth - 1 - maxX, shiftX));
        shiftY = Math.Max(-inkTop, Math.Min(cellHeight - 1 - maxY, shiftY));
        var glyphs = new bool[256][,];
        for (int code = 32; code < 256; code++)
        {
            var glyph = new bool[CellWidth, cellHeight];
            glyphs[code] = glyph;
            if (raw[code] == null) continue;
            for (int y = 0; y < cellHeight; y++)
                for (int x = 0; x < CellWidth; x++)
                {
                    int sx = x - shiftX, sy = y - shiftY;
                    glyph[x, y] = sx >= 0 && sy >= 0 && sx < size && sy < size && raw[code][sx, sy];
                }
        }
        _layout = new Layout
        {
            Rows = rows, CellHeight = cellHeight, Top = (IcpDevice.Height - rows * cellHeight) / 2,
            Columns = Columns, CellWidth = CellWidth, Left = (IcpDevice.Width - Columns * CellWidth) / 2,
            Version = Interlocked.Increment(ref _version), Glyphs = glyphs
        };
    }

    // the lettering on offer. Windows fonts were tried and looked bad on this screen: they are gone.
    public static List<string> FixedFonts()
    {
        var names = new List<string>();
        if (DedAvailable) names.Add(Ded);
        names.Add(BuiltIn);
        return names;
    }
    public byte[] Render()
    {
        Layout layout = Current;
        int Rows = layout.Rows, CellHeight = layout.CellHeight, Columns = layout.Columns, CellWidth = layout.CellWidth, Left = layout.Left;
        var frame = new byte[IcpDevice.FrameBytes];
        if (Big != null && Big.Length > 0) { RenderBig(frame, layout); return frame; }
        for (int row = 0; row < Rows; row++)
        {
            string text = Text[row] ?? "";
            string mask = Mask[row] ?? "";
            for (int column = 0; column < Columns; column++)
            {
                int code = column < text.Length ? text[column] : ' ';
                if (code < 32 || code > 255) code = '?';
                bool inverse = column < mask.Length && mask[column] == '1';
                if (code == ' ' && !inverse) continue;
                bool[,] glyph = layout.Glyphs[code];
                for (int y = 0; y < CellHeight; y++)
                    for (int x = 0; x < CellWidth; x++)
                    {
                        if (glyph[x, y] == inverse) continue;
                        int px = Left + column * CellWidth + x, py = layout.Top + row * CellHeight + y;
                        frame[py * IcpDevice.RowBytes + (px >> 3)] |= (byte)(1 << (px & 7));
                    }
            }
        }
        return frame;
    }

    public Bitmap ToBitmap(int scale)
    {
        byte[] frame = Render();
        var bitmap = new Bitmap(IcpDevice.Width * scale, IcpDevice.Height * scale);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        using (var lit = new SolidBrush(Color.FromArgb(120, 255, 90)))
        {
            graphics.Clear(Color.FromArgb(10, 20, 10));
            for (int y = 0; y < IcpDevice.Height; y++)
                for (int x = 0; x < IcpDevice.Width; x++)
                    if ((frame[y * IcpDevice.RowBytes + (x >> 3)] & (1 << (x & 7))) != 0)
                        graphics.FillRectangle(lit, x * scale, y * scale, scale - 1, scale - 1);
        }
        return bitmap;
    }

    public void SavePreview(string path)
    {
        using (Bitmap bitmap = ToBitmap(4)) bitmap.Save(path, ImageFormat.Png);
    }
}

// ---------------------------------------------------------------------------------------------
// The tray app
// ---------------------------------------------------------------------------------------------
// Military grid reference (MGRS) of a latitude and longitude, to 10 metres, as the helicopters use it.
static class Mgrs
{
    static readonly string[] Helicopters = { "AH-64", "CH-47", "UH-1", "UH-60", "OH-58", "OH-6", "Mi-8", "Mi-24", "Ka-50", "SA342" };

    public static bool IsHelicopter(string aircraft)
    {
        foreach (string name in Helicopters) if (aircraft.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string Of(double latitude, double longitude)
    {
        if (latitude < -80 || latitude > 84) return "POSITION";      // the grid does not cover the poles
        while (longitude < -180) longitude += 360;
        while (longitude >= 180) longitude -= 360;
        int zone = (int)Math.Floor((longitude + 180) / 6) + 1;
        // the two places where the zones are not 6 degrees wide: south-west Norway and Svalbard
        if (latitude >= 56 && latitude < 64 && longitude >= 3 && longitude < 12) zone = 32;
        if (latitude >= 72)
        {
            if (longitude >= 0 && longitude < 9) zone = 31;
            else if (longitude >= 9 && longitude < 21) zone = 33;
            else if (longitude >= 21 && longitude < 33) zone = 35;
            else if (longitude >= 33 && longitude < 42) zone = 37;
        }
        double easting, northing;
        Utm(latitude, longitude, zone, out easting, out northing);

        char band = "CDEFGHJKLMNPQRSTUVWX"[Math.Min(19, (int)Math.Floor((latitude + 80) / 8))];
        string columns = zone % 3 == 1 ? "ABCDEFGH" : zone % 3 == 2 ? "JKLMNPQR" : "STUVWXYZ";
        const string rows = "ABCDEFGHJKLMNPQRSTUV";
        int column = (int)Math.Floor(easting / 100000) - 1;
        if (column < 0) column = 0; if (column > 7) column = 7;
        int row = ((int)Math.Floor(northing / 100000) + (zone % 2 == 0 ? 5 : 0)) % 20;
        // 10 metre precision: four digits each, cut off, never rounded up
        int east = (int)Math.Floor(easting % 100000 / 10), north = (int)Math.Floor(northing % 100000 / 10);
        return zone.ToString("00") + band + " " + columns[column] + rows[row] + " " + east.ToString("0000") + " " + north.ToString("0000");
    }

    // transverse Mercator on the WGS 84 ellipsoid
    static void Utm(double latitude, double longitude, int zone, out double easting, out double northing)
    {
        const double a = 6378137.0, f = 1 / 298.257223563, k0 = 0.9996;
        double e2 = f * (2 - f), ep2 = e2 / (1 - e2);
        double phi = latitude * Math.PI / 180, lambda = (longitude - (zone * 6 - 183)) * Math.PI / 180;
        double sin = Math.Sin(phi), cos = Math.Cos(phi), tan = Math.Tan(phi);
        double N = a / Math.Sqrt(1 - e2 * sin * sin), T = tan * tan, C = ep2 * cos * cos, A = lambda * cos;
        double e4 = e2 * e2, e6 = e4 * e2;
        double M = a * ((1 - e2 / 4 - 3 * e4 / 64 - 5 * e6 / 256) * phi
            - (3 * e2 / 8 + 3 * e4 / 32 + 45 * e6 / 1024) * Math.Sin(2 * phi)
            + (15 * e4 / 256 + 45 * e6 / 1024) * Math.Sin(4 * phi)
            - (35 * e6 / 3072) * Math.Sin(6 * phi));
        easting = k0 * N * (A + (1 - T + C) * A * A * A / 6 + (5 - 18 * T + T * T + 72 * C - 58 * ep2) * Math.Pow(A, 5) / 120) + 500000;
        northing = k0 * (M + N * tan * (A * A / 2 + (5 - T + 9 * C + 4 * C * C) * Math.Pow(A, 4) / 24
            + (61 - 58 * T + T * T + 600 * C - 330 * ep2) * Math.Pow(A, 6) / 720));
        if (latitude < 0) northing += 10000000;
    }
}

sealed class Bridge : ApplicationContext
{
    public const int Port = 42190;
    const double PacketTimeout = 3.0, Resend = 2.0, Retry = 2.0;
    // Changing numbers are drawn at most five times a second (more only smears on this screen); the flicker once blamed on
    // redrawing was SimAppPro drawing over us. A button press is drawn at once.
    const double Calm = 0.2;
    volatile bool _urgent;

    readonly object _gate = new object();
    readonly NotifyIcon _tray;
    readonly MenuItem _statusItem;
    readonly System.Windows.Forms.Timer _uiTimer;
    readonly Thread _receiver, _writer;
    readonly AutoResetEvent _wake = new AutoResetEvent(false);
    volatile bool _stop;
    UdpClient _udp;

    public readonly Settings Settings = Settings.Load();
    MainForm _window;
    volatile bool _showWindow;      // test hook: open the window at the next timer tick
    Screen _preview;                // what was last drawn, for the window

    // tuning a radio from the ICP: COM1 / COM2 start it, the keypad types the frequency, ENTR sets it
    const int Com1 = 1, Com2 = 2, Rcl = 10, Entr = 14, Seq = 23, Rtn = 25;
    const double EntrySeconds = 10;
    Dictionary<int, string> _radios = new Dictionary<int, string>();    // radio number -> name, as the aircraft offers them
    int _entry;                     // radio being tuned, 0 = none
    string _typed = "";
    DateTime _entryUntil = DateTime.MinValue;
    IPEndPoint _dcs;                // where the DCS script sends from: commands go back there

    // Every other button does the job chosen for it in the window (Jobs, in Setup.cs). While a frequency is being
    // typed, LIST shows the saved frequencies whatever its job is.
    const int ListButton = 4;
    Dictionary<int, string> _jobs = new Dictionary<int, string>();     // button -> job id, a copy of the settings
    bool[] _guard = new bool[3];            // radio number -> it was put on guard by a button
    int[] _savedAt = { -1, -1, -1 };        // radio number -> the saved frequency it was last stepped to
    string[] _note;                         // a short message shown over the screen until _noteUntil
    DateTime _noteUntil = DateTime.MinValue;
    bool _timer, _timerEntry;               // the countdown is running / its time is being typed
    DateTime _timerEnd;
    Dictionary<string, List<string>> _pages = new Dictionary<string, List<string>>();   // the pages as the DCS script sent them: eng, flt, fuel, caut
    string _threat;                         // "launch" or "lock" while the radar warning receiver says so, else null
    bool _alerts = true;                    // flash the screen for them (a copy of the setting)
    string _flashLaunch = "slow", _flashLock = "slow";    // how each alert flashes (Flash, in Setup.cs)
    DateTime _demoStart = DateTime.MinValue;                // "Show me" in the window: a lock, then a launch
    volatile bool _alarm;                   // an alert is on the screen: redraw exactly when its flash changes
    volatile int _alarmWait = 250;          // milliseconds until that change
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint milliseconds);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint milliseconds);

    // the alert to show now, or null. Call with _gate held
    string Threat(DateTime now)
    {
        double demo = (now - _demoStart).TotalSeconds;
        if (demo >= 0 && demo < 4) return "lock";
        if (demo >= 4 && demo < 9) return "launch";
        return _alerts ? _threat : null;
    }

    // a missile is being guided at you: this takes the whole screen, over anything else
    Screen LaunchScreen(DateTime now)
    {
        // the words blink on and off; the screen behind them stays dark
        return new Screen { Big = Flash.Lit(_flashLaunch, now) ? new[] { "MISSILE", "LAUNCH" } : new string[0] };
    }

    // a radar is locked on: a blinking label at the left of the empty third line, the rest stays readable
    void MarkLock(Screen screen, DateTime now)
    {
        const string label = "RADAR LOCK ";
        if (!Flash.Lit(_flashLock, now)) return;        // the label blinks on and off; no lit block behind it
        string line = (screen.Text[2] ?? "").PadRight(Screen.Columns);
        screen.Text[2] = label + line.Substring(label.Length);
    }

    // the alerts without DCS, over a pretend screen
    Screen DemoScreen(DateTime now)
    {
        if (Threat(now) == "launch") return LaunchScreen(now);
        Screen screen = Screen.Of("COM1 305.000", "COM2 127.500", "", "FUEL 10570", "RPM 87 88");
        MarkLock(screen, now);
        return screen;
    }

    // the window's "Show me": four seconds of radar lock, then five of missile launch
    public void ShowAlerts()
    {
        lock (_gate) _demoStart = DateTime.UtcNow;
        _wake.Set();
    }
    List<CockpitControl> _controls = new List<CockpitControl>();        // cockpit controls put on buttons, a copy of the settings
    readonly HashSet<int> _controlDown = new HashSet<int>();            // buttons whose cockpit control is held down
    readonly Dictionary<int, string> _repeat = new Dictionary<int, string>();   // button -> command sent again while it is held
    System.Threading.Timer _repeatTimer;
    const double ShowSeconds = 8;
    static readonly System.Globalization.CultureInfo Plain = System.Globalization.CultureInfo.InvariantCulture;
    int _list = -1;                 // page of the saved frequencies shown while tuning, -1 = typing
    string[] _savedNames = new string[9];
    int[] _savedKhz = new int[9];
    int _watch;                     // stopwatch: 0 cleared, 1 running, 2 stopped
    DateTime _watchStart;
    TimeSpan _watchHeld;
    string _show;                   // "wx", "pos" or a page of the script: shown over the normal screen until _showUntil
    DateTime _showUntil = DateTime.MinValue;
    List<string> _wx = new List<string>();
    double[] _pos, _mark;           // latitude, longitude, altitude in metres
    double? _variation;             // degrees true north lies east of magnetic north, when the script could tell

    List<string> _lines;            // the aircraft's screen as the DCS script sent it; null = leave the ICP alone
    string _aircraft = "";
    DateTime _lastPacket = DateTime.MinValue;
    DateTime _testUntil = DateTime.MinValue;
    Screen _testScreen;
    string _deviceStatus = "Starting";

    public Bridge()
    {
        _statusItem = new MenuItem("Starting") { Enabled = false };
        var menu = new ContextMenu(new[]
        {
            new MenuItem("ICP Bridge " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3)) { Enabled = false },
            _statusItem,
            new MenuItem("-"),
            new MenuItem("Open ICP Bridge", delegate { ShowWindow(); }),
            new MenuItem("Show test screen", delegate { ShowTest(); }),
            new MenuItem("Open log", delegate { OpenLog(); }),
            new MenuItem("-"),
            new MenuItem("Exit", delegate { ExitThread(); })
        });
        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "ICP Bridge", ContextMenu = menu, Visible = true };
        try { _tray.Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }
        _tray.DoubleClick += delegate { ShowWindow(); };
        CopySettings();
        ThreadPool.QueueUserWorkItem(delegate { Dcs.Refresh(Settings); });

        _receiver = new Thread(Receive) { IsBackground = true, Name = "udp" };
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "icp" };
        _receiver.Start();
        _writer.Start();
        new Thread(ButtonLoop) { IsBackground = true, Name = "buttons" }.Start();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _uiTimer.Tick += delegate { RefreshStatus(); if (_showWindow) { _showWindow = false; ShowWindow(); } };
        _uiTimer.Start();
        Log.Write("Started, listening on 127.0.0.1:" + Port);
        if (Settings.FirstRun) { Settings.Save(); ShowWindow(); }
    }

    public void ShowWindow()
    {
        if (_window == null || _window.IsDisposed) _window = new MainForm(this);
        _window.Show();
        _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    void CopySettings()
    {
        lock (_gate)
        {
            _jobs = new Dictionary<int, string>(Settings.Jobs);
            _controls = new List<CockpitControl>(Settings.Controls);
            _alerts = Settings.Alerts;
            _flashLaunch = Settings.FlashLaunch;
            _flashLock = Settings.FlashLock;
            _savedNames = (string[])Settings.SavedNames.Clone();
            _savedKhz = (int[])Settings.SavedKhz.Clone();
        }
        try { Screen.SetStyle(Settings.Text); }
        catch (Exception e) { Log.Write("Text style: " + e.Message); Screen.SetStyle(new TextStyle()); }
    }

    public string Aircraft { get { lock (_gate) return _aircraft; } }

    // called by the window after it changed a setting
    public void ApplySettings()
    {
        Settings.Save();
        CopySettings();
        ThreadPool.QueueUserWorkItem(delegate { Dcs.Refresh(Settings); });
        _wake.Set();
    }

    public void GetStatus(out string icp, out string dcs, out string page, out Screen preview)
    {
        lock (_gate)
        {
            bool live = (DateTime.UtcNow - _lastPacket).TotalSeconds < PacketTimeout;
            icp = _deviceStatus;
            dcs = !live ? "No data. Either DCS is not in a mission, or the export script is not installed (see Setup)."
                : _aircraft == "" ? "Connected, not in an aircraft" : "Connected, flying " + _aircraft;
            page = !live || _aircraft == "" ? "" : _lines == null ? "Left alone in this aircraft (SimAppPro draws the F-16 DED)" : "Radios, fuel and engines";
            preview = _preview;
        }
    }

    void RefreshStatus()
    {
        string status;
        lock (_gate)
        {
            bool live = (DateTime.UtcNow - _lastPacket).TotalSeconds < PacketTimeout;
            string dcs = !live ? "DCS: no data" : _lines == null ? "DCS: " + _aircraft + " (screen left alone)" : "DCS: " + _aircraft;
            status = _deviceStatus + " | " + dcs;
        }
        _statusItem.Text = status;
        string tip = "ICP Bridge - " + status;
        _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    public void ShowTest()
    {
        lock (_gate)
        {
            _testScreen = Screen.Of("ICP BRIDGE  TEST SCREEN", "ABCDEFGHIJKLMNOPQRSTUVWX", "0123456789 :*<>[]+-/.%", "THE ICP SCREEN WORKS", DateTime.Now.ToString("HH:mm:ss"));
            _testScreen.Mask[0] = "11111111111";
            _testUntil = DateTime.UtcNow.AddSeconds(8);
        }
        _wake.Set();
    }

    // shows a screen on the ICP for a few seconds, over whatever is there
    public void ShowFor(Screen screen, double seconds)
    {
        _urgent = true;
        lock (_gate) { _testScreen = screen; _testUntil = DateTime.UtcNow.AddSeconds(seconds); }
        _wake.Set();
    }

    static void OpenLog()
    {
        try { System.Diagnostics.Process.Start(Path.Combine(Store.Folder, "IcpBridge.log")); } catch { }
    }

    void Receive()
    {
        try { _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, Port)); }
        catch (Exception e)
        {
            Log.Write("Cannot listen on port " + Port + ": " + e.Message);
            lock (_gate) _deviceStatus = "Port " + Port + " is in use";
            return;
        }
        Encoding latin = Encoding.GetEncoding(28591);
        var from = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop)
        {
            try
            {
                byte[] data = _udp.Receive(ref from);
                Parse(latin.GetString(data), from);
                _wake.Set();
            }
            catch (SocketException) { if (_stop) return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception e) { Log.Write("Receive: " + e.Message); }
        }
    }

    void Parse(string packet, IPEndPoint from)
    {
        string[] lines = packet.Split('\n');
        if (lines.Length == 0 || !lines[0].StartsWith("icpbridge")) return;
        // test hooks: act as if an ICP button was pressed / save what is on screen to snapshot.png
        if (lines[0].StartsWith("icpbridge-press "))
        {
            int button;
            if (int.TryParse(lines[0].Substring(16).Trim(), out button)) { Press(button); Thread.Sleep(120); Release(button); }
            return;
        }
        if (lines[0].StartsWith("icpbridge-window")) { _showWindow = true; return; }
        if (lines[0].StartsWith("icpbridge-shots"))
        {
            MainForm window = _window;
            if (window != null && window.IsHandleCreated) window.BeginInvoke((MethodInvoker)window.SaveShots);
            return;
        }
        if (lines[0].StartsWith("icpbridge-snap"))
        {
            Screen shown;
            lock (_gate) shown = (DateTime.UtcNow - _lastPacket).TotalSeconds < PacketTimeout ? CurrentScreen() : null;
            (shown ?? new Screen()).SavePreview(Path.Combine(Store.Folder, "snapshot.png"));
            return;
        }
        List<string> screenLines = null;
        string aircraft = "";
        var radios = new Dictionary<int, string>();
        var wx = new List<string>();
        var pages = new Dictionary<string, List<string>>();
        string threat = null;
        double[] pos = null;
        double? variation = null;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.StartsWith("aircraft ")) aircraft = line.Substring(9).Trim();
            else if (line.StartsWith("r "))
            {
                string[] parts = line.Split(new[] { ' ' }, 3);
                int slot;
                if (parts.Length == 3 && int.TryParse(parts[1], out slot)) radios[slot] = parts[2].Trim();
            }
            else if (line.StartsWith("w ")) wx.Add(line.Substring(2));
            else if (line.StartsWith("p "))
            {
                int space = line.IndexOf(' ', 2);
                string page = space < 0 ? line.Substring(2) : line.Substring(2, space - 2);
                if (!pages.ContainsKey(page)) pages[page] = new List<string>();
                pages[page].Add(space < 0 ? "" : line.Substring(space + 1));
            }
            else if (line.StartsWith("root ")) Dcs.SeenRoot = line.Substring(5).Trim();
            else if (line.StartsWith("t ")) threat = line.Substring(2).Trim();
            else if (line.StartsWith("d var "))
            {
                double value;
                if (double.TryParse(line.Substring(6).Trim(), System.Globalization.NumberStyles.Float, Plain, out value)) variation = value;
            }
            else if (line.StartsWith("d pos "))
            {
                string[] parts = line.Substring(6).Trim().Split(' ');
                double lat, lon, alt;
                if (parts.Length == 3
                    && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, Plain, out lat)
                    && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, Plain, out lon)
                    && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, Plain, out alt))
                    pos = new[] { lat, lon, alt };
            }
            else if (line.StartsWith("page ")) screenLines = new List<string>();      // the screen's lines follow
            else if (line.StartsWith("l ") && screenLines != null) screenLines.Add(line.Substring(2));
        }
        lock (_gate)
        {
            // the first data after a silence, or another aircraft: wake the screen up before drawing
            if (aircraft != _aircraft || (DateTime.UtcNow - _lastPacket).TotalSeconds > PacketTimeout) IcpDevice.InitWanted = true;
            if (aircraft != _aircraft)
            {
                _entry = 0; _show = null; _mark = null; _note = null; _timerEntry = false;
                _guard = new bool[3];
                _savedAt = new[] { -1, -1, -1 };
                _controlDown.Clear();
                _repeat.Clear();
            }
            _radios = radios;
            _wx = wx;
            _pages = pages;
            if (threat != _threat)
            {
                if (threat != null) Log.Write("Radar warning: " + threat);
                _threat = threat;
                _urgent = true;
            }
            _pos = pos;
            _variation = variation;
            _dcs = new IPEndPoint(from.Address, from.Port);
            _lines = screenLines;
            _aircraft = aircraft;
            _lastPacket = DateTime.UtcNow;
        }
    }

    // call with _gate held
    Screen CurrentScreen()
    {
        if (_lines == null) return null;
        if (_entry != 0)
        {
            string name;
            if (DateTime.UtcNow < _entryUntil && _radios.TryGetValue(_entry, out name))
            {
                if (_list >= 0) return ListScreen();
                string typed = _typed.PadRight(6, '_');
                return Screen.Of("TUNE " + name, "", "   " + typed.Substring(0, 3) + "." + typed.Substring(3) + " MHZ", "", "ENTR SET   RCL BACK");
            }
            _entry = 0;     // nothing typed for a while: back to the normal screen
        }
        DateTime now = DateTime.UtcNow;
        string threat = Threat(now);
        if (threat == "launch") return LaunchScreen(now);        if (_timerEntry)
        {
            if (now < _entryUntil)
            {
                // typed like a microwave: 5 0 0 is five minutes, 9 0 is ninety seconds
                string typed = _typed.PadLeft(4, '_');
                return Screen.Of("TIMER", "", "   " + typed.Substring(0, 2) + ":" + typed.Substring(2) + "  MIN:SEC", "", "ENTR START  RCL BACK");
            }
            _timerEntry = false;
        }
        if (_note != null)
        {
            if (now < _noteUntil) return Screen.Of(_note);
            _note = null;
        }
        if (_show != null)
        {
            if (now < _showUntil)
            {
                if (_show == "wx") return WeatherScreen();
                if (_show == "pos") return PositionScreen();
                List<string> page;
                return _pages.TryGetValue(_show, out page) && page.Count > 0 ? Screen.Of(page.ToArray()) : Screen.Of("NO DATA FOR THIS PAGE");
            }
            _show = null;
        }
        Screen screen = Screen.Of(_lines.ToArray());
        if (threat == "lock") MarkLock(screen, now);
        if (_timer)
        {
            // the countdown sits at the right end of the empty third line; at zero it flashes for a quarter of a minute
            double left = (_timerEnd - now).TotalSeconds;
            if (left < -15) _timer = false;
            else
            {
                int seconds = (int)Math.Ceiling(Math.Max(0, left));
                string label = "TIMER " + (seconds / 60).ToString("00") + ":" + (seconds % 60).ToString("00");
                string line = (screen.Text[2] ?? "").PadRight(Screen.Columns);
                screen.Text[2] = line.Substring(0, Screen.Columns - label.Length) + label;
                if (left <= 0 && (int)(-left * 2) % 2 == 0)
                {
                    string before = (screen.Mask[2] ?? "").PadRight(Screen.Columns, '0');
                    screen.Mask[2] = before.Substring(0, Screen.Columns - label.Length) + new string('1', label.Length);
                }
            }
        }
        if (_watch != 0)
        {
            // the stopwatch sits at the right end of the second line
            TimeSpan time = _watch == 1 ? DateTime.UtcNow - _watchStart : _watchHeld;
            string label = " T " + (time.TotalHours >= 1 ? (int)time.TotalHours + ":" : "") + time.Minutes.ToString("00") + ":" + time.Seconds.ToString("00");
            string line = (screen.Text[1] ?? "").PadRight(Screen.Columns);
            screen.Text[1] = line.Substring(0, Screen.Columns - label.Length) + label;
        }
        return screen;
    }

    // call with _gate held
    Screen ListScreen()
    {
        bool any = false;
        foreach (int khz in _savedKhz) if (khz > 0) any = true;
        if (!any) return Screen.Of("NO SAVED FREQUENCIES", "", "ADD THEM IN THE", "ICP BRIDGE WINDOW");
        var lines = new List<string>();
        for (int i = _list * 5; i < 9 && lines.Count < 5; i++)
            lines.Add((i + 1) + " " + (_savedKhz[i] > 0
                ? (_savedNames[i] ?? "").PadRight(10) + (_savedKhz[i] / 1000.0).ToString("000.000", Plain)
                : "---"));
        if (_list > 0) lines.Add("LIST = 1 TO 5");
        return Screen.Of(lines.ToArray());
    }

    // call with _gate held
    Screen WeatherScreen()
    {
        return _wx.Count == 0 ? Screen.Of("WEATHER", "", "NO DATA") : Screen.Of(_wx.ToArray());
    }

    static string Angle(double value, string plus, string minus, string degrees)
    {
        string side = value >= 0 ? plus : minus;
        value = Math.Abs(value);
        int whole = (int)value;
        double minutes = (value - whole) * 60;
        if (minutes >= 59.9995) { minutes = 0; whole++; }
        return side + " " + whole.ToString(degrees) + " " + minutes.ToString("00.000", Plain);
    }

    // call with _gate held
    Screen PositionScreen()
    {
        if (_pos == null) return Screen.Of("POSITION", "", "NO DATA");
        string mark = "A-G AGAIN SETS MARK";
        if (_mark != null)
        {
            // true bearing and distance from here to the mark
            double toRad = Math.PI / 180, lat1 = _pos[0] * toRad, lat2 = _mark[0] * toRad, dLon = (_mark[1] - _pos[1]) * toRad, dLat = lat2 - lat1;
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            double miles = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)) * 3440.065;
            double bearing = Math.Atan2(Math.Sin(dLon) * Math.Cos(lat2), Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLon)) / toRad;
            // magnetic when the script knows the variation, true (marked T) otherwise
            int whole = ((int)Math.Round(bearing - (_variation ?? 0)) % 360 + 360) % 360;
            if (miles < 0.05) whole = 0;
            mark = "MARK " + whole.ToString("000") + (_variation.HasValue ? "M  " : "T  ") + miles.ToString("0.0", Plain) + " NM";
        }
        return Screen.Of(Mgrs.IsHelicopter(_aircraft) ? Mgrs.Of(_pos[0], _pos[1]) : "POSITION",
            Angle(_pos[0], "N", "S", "00"),
            Angle(_pos[1], "E", "W", "000"),
            "ALT " + Math.Round(_pos[2] * 3.28084).ToString("0", Plain) + " FT",
            mark);
    }

    void Press(int button)
    {
        _urgent = true;
        lock (_gate)
        {
            if (_lines == null) return;
            DateTime now = DateTime.UtcNow;
            bool tuning = _entry != 0 && now < _entryUntil;
            bool timing = _timerEntry && now < _entryUntil;
            int slot = button == Com1 ? 1 : button == Com2 ? 2 : 0;
            if (slot != 0 && _radios.ContainsKey(slot))
            {
                // COM1 / COM2 start tuning that radio; the same button again gives up
                _entry = tuning && _entry == slot ? 0 : slot;
                _timerEntry = false;
                _typed = "";
                _list = -1;
                _show = null;
                _note = null;
                _entryUntil = now.AddSeconds(EntrySeconds);
                _wake.Set();
                return;
            }
            int key = Dcs.DigitOf(button);
            if (tuning)
            {
                if (button == ListButton) _list = _list < 0 ? 0 : (_list + 1) % 2;      // the saved frequencies, 1-5 then 6-9
                else if (key >= 0 && _list >= 0)
                {
                    if (key < 1 || _savedKhz[key - 1] <= 0) return;
                    Tune(_entry, _savedKhz[key - 1].ToString("000000"));
                    _entry = 0;
                }
                else if (key >= 0) { if (_typed.Length < 6) _typed += (char)('0' + key); }
                else if (button == Rcl && _list >= 0) _list = -1;
                else if (button == Rcl) { if (_typed.Length == 0) _entry = 0; else _typed = _typed.Substring(0, _typed.Length - 1); }
                else if (button == Rtn) _entry = 0;
                else if (button == Entr)
                {
                    if (_typed.Length < 3) return;      // at least the whole megahertz
                    Tune(_entry, _typed.PadRight(6, '0'));
                    _entry = 0;
                }
                else return;
                _entryUntil = now.AddSeconds(EntrySeconds);
                _wake.Set();
                return;
            }
            string job;
            _jobs.TryGetValue(button, out job);
            if (timing)
            {
                if (key >= 0) { if (_typed.Length < 4) _typed += (char)('0' + key); }
                else if (button == Rcl) { if (_typed.Length == 0) _timerEntry = false; else _typed = _typed.Substring(0, _typed.Length - 1); }
                else if (button == Rtn || job == "timer") _timerEntry = false;
                else if (button == Entr)
                {
                    int value = _typed.Length == 0 ? 0 : int.Parse(_typed);
                    int seconds = value / 100 * 60 + value % 100;
                    if (seconds <= 0) return;
                    _timerEnd = now.AddSeconds(seconds);
                    _timer = true;
                    _timerEntry = false;
                }
                else return;
                _entryUntil = now.AddSeconds(EntrySeconds);
                _wake.Set();
                return;
            }
            CockpitControl control = ControlFor(button);
            if (control != null)
            {
                // in this aircraft the button works a cockpit control, as a DCS binding would
                if (control.Down >= 0) Send(control.Command(control.Down, control.VDown, "1"));
                _controlDown.Add(button);
                if (control.Pressed >= 0)
                {
                    string again = control.Command(control.Pressed, control.VPressed, "1");
                    Send(again);
                    _repeat[button] = again;
                    if (_repeatTimer == null)
                        _repeatTimer = new System.Threading.Timer(delegate { lock (_gate) foreach (string command in _repeat.Values) Send(command); }, null, 100, 100);
                }
                return;
            }
            if (job == null || job == "none") return;
            switch (job)
            {
                case "swap":
                    Send("swap");
                    _guard = new bool[3];
                    break;
                case "guard1": Guard(1); break;
                case "guard2": Guard(2); break;
                case "next1": Step(1, 1, now); break;
                case "prev1": Step(1, -1, now); break;
                case "next2": Step(2, 1, now); break;
                case "prev2": Step(2, -1, now); break;
                case "watch":
                    // start, stop, clear
                    if (_watch == 0) { _watch = 1; _watchStart = now; }
                    else if (_watch == 1) { _watch = 2; _watchHeld = now - _watchStart; }
                    else _watch = 0;
                    _show = null;
                    break;
                case "timer":
                    // running or flashing: clear it; otherwise ask for the time
                    if (_timer) _timer = false;
                    else { _timerEntry = true; _typed = ""; _show = null; _note = null; _entryUntil = now.AddSeconds(EntrySeconds); }
                    break;
                case "pos":
                    // shows where you are; pressed again while it shows, it marks the spot
                    if (_show == "pos" && now < _showUntil && _pos != null) _mark = (double[])_pos.Clone();
                    _show = "pos";
                    _showUntil = now.AddSeconds(ShowSeconds);
                    break;
                case "wx":
                case "eng":
                case "flt":
                case "fuel":
                case "caut":
                    // a page stays until its button is pressed again (another page's button swaps it; COM1 / COM2 leave it)
                    _show = _show == job && now < _showUntil ? null : job;
                    _showUntil = now.AddHours(24);
                    break;
                case "wake":
                    IcpDevice.InitWanted = true;
                    break;
                default: return;
            }
            _wake.Set();
        }
    }

    static string Centre(string text)
    {
        return (new string(' ', Math.Max(0, (Screen.Columns - text.Length) / 2)) + text).PadRight(Screen.Columns);
    }

    // the cockpit control this button has in the aircraft being flown, or null. Call with _gate held
    CockpitControl ControlFor(int button)
    {
        foreach (CockpitControl control in _controls)
            if (control.Button == button && Dcs.Matches(control.Mod, _aircraft)) return control;
        return null;
    }

    void Release(int button)
    {
        lock (_gate)
        {
            _repeat.Remove(button);
            if (!_controlDown.Remove(button)) return;
            CockpitControl control = ControlFor(button);
            if (control != null && control.Up >= 0) Send(control.Command(control.Up, control.VUp, "0"));
        }
    }

    // a radio goes to the emergency frequency of its band; the same button again brings it back. Call with _gate held
    void Guard(int slot)
    {
        string name;
        if (!_radios.TryGetValue(slot, out name)) return;
        if (_guard[slot]) { Send("back " + slot); _guard[slot] = false; return; }
        Tune(slot, name.StartsWith("V") ? "121500" : "243000");
        _guard[slot] = true;
    }

    // a radio goes to the next (or previous) saved frequency, and the screen names it for a moment. Call with _gate held
    void Step(int slot, int direction, DateTime now)
    {
        string radio;
        if (!_radios.TryGetValue(slot, out radio)) return;
        int at = _savedAt[slot];
        if (at < 0 && direction < 0) at = 0;
        for (int tries = 0; tries < 9; tries++)
        {
            at = ((at + direction) % 9 + 9) % 9;
            if (_savedKhz[at] <= 0) continue;
            _savedAt[slot] = at;
            Tune(slot, _savedKhz[at].ToString("000000"));
            _note = new[] { radio, "", (at + 1) + " " + (_savedNames[at] ?? ""), "  " + (_savedKhz[at] / 1000.0).ToString("000.000", Plain) + " MHZ" };
            _noteUntil = now.AddSeconds(2.5);
            return;
        }
        _note = new[] { "NO SAVED FREQUENCIES", "", "ADD THEM IN THE", "ICP BRIDGE WINDOW" };
        _noteUntil = now.AddSeconds(4);
    }
    // sends a command to the DCS script; call with _gate held
    void Send(string command)
    {
        try
        {
            byte[] data = Encoding.ASCII.GetBytes(command);
            if (_udp != null && _dcs != null) _udp.Send(data, data.Length, _dcs);
        }
        catch (Exception e) { Log.Write("Send: " + e.Message); }
    }

    // asks the DCS script to set a radio; call with _gate held
    void Tune(int slot, string khz)
    {
        string name;
        _radios.TryGetValue(slot, out name);
        Log.Write("Tune " + name + " to " + khz.Substring(0, 3) + "." + khz.Substring(3));
        if (slot >= 0 && slot < _guard.Length) _guard[slot] = false;
        try
        {
            byte[] data = Encoding.ASCII.GetBytes("tune " + slot + " " + khz);
            if (_udp != null && _dcs != null) _udp.Send(data, data.Length, _dcs);
        }
        catch (Exception e) { Log.Write("Tune: " + e.Message); }
    }

    void ButtonLoop()
    {
        bool reported = false;
        while (!_stop)
        {
            IcpDevice.Buttons buttons = null;
            try { buttons = IcpDevice.Buttons.TryOpen(); } catch (Exception e) { Log.Write("Buttons: " + e.Message); }
            if (buttons == null) { Thread.Sleep(2000); continue; }
            using (buttons)
            {
                HashSet<int> before = null;
                while (!_stop)
                {
                    HashSet<int> down = buttons.Read();
                    if (down == null) break;
                    if (down == IcpDevice.Buttons.Unreadable) continue;
                    if (before == null)
                    {
                        if (!reported)
                        {
                            reported = true;
                            var held = new List<int>(down);
                            held.Sort();
                            Log.Write("ICP buttons connected; held at start: " + (held.Count == 0 ? "none" : string.Join(", ", held)));
                        }
                    }
                    else
                    {
                        foreach (int button in down)
                            if (!before.Contains(button))
                            {
                                Press(button);
                            }
                        foreach (int button in before)
                            if (!down.Contains(button)) Release(button);
                    }
                    before = down;
                }
            }
            Thread.Sleep(1000);
        }
    }

    void WriteLoop()
    {
        IcpDevice device = null;
        string shownKey = null;         // what we last drew; null = we are not drawing
        DateTime lastSend = DateTime.MinValue, lastTry = DateTime.MinValue;
        int alarmFrames = 0; double alarmTotal = 0, alarmSlowest = 0; DateTime alarmSince = DateTime.MinValue;    // how the ICP kept up with an alert
        while (true)
        {
            if (!_alarm && alarmFrames > 0)
            {
                Log.Write("Alert over: " + alarmFrames + " pictures in " + (DateTime.UtcNow - alarmSince).TotalSeconds.ToString("0.0") + " s, the ICP took "
                    + (alarmTotal / alarmFrames * 1000).ToString("0") + " ms a picture on average, " + (alarmSlowest * 1000).ToString("0") + " ms at worst");
                alarmFrames = 0; alarmTotal = 0; alarmSlowest = 0;
            }
            // During an alert the loop sleeps until the moment the flash changes, so every lit and dark time has
            // the same length. (Looking every 30 ms made them uneven, which looked like lag.) Windows is asked for
            // one-millisecond timing meanwhile; data packets may wake the loop early, then nothing has changed.
            bool before = _alarm;
            _wake.WaitOne(_alarm ? Math.Max(1, Math.Min(250, _alarmWait)) : 250);
            Screen target;
            lock (_gate)
            {
                DateTime now = DateTime.UtcNow;
                string alert = Threat(now);
                _alarm = alert != null;
                _alarmWait = alert == null ? 250 : Flash.UntilChange(alert == "launch" ? _flashLaunch : _flashLock, now);
                if (_alarm != before) { if (_alarm) timeBeginPeriod(1); else timeEndPeriod(1); }
                if (_stop) target = null;
                else if (now < _testUntil) target = _testScreen;
                else if ((now - _lastPacket).TotalSeconds < PacketTimeout) target = CurrentScreen();
                else if (_alarm) target = DemoScreen(now);
                else target = null;
            }

            lock (_gate) _preview = target;
            if (target == null && shownKey == null) { if (_stop) break; continue; }

            if (device == null)
            {
                if ((DateTime.UtcNow - lastTry).TotalSeconds < Retry && !_stop) continue;
                lastTry = DateTime.UtcNow;
                string message;
                device = IcpDevice.TryOpen(out message);
                lock (_gate) _deviceStatus = message;
                if (device == null) { if (_stop) break; continue; }
                Log.Write(message);
                shownKey = shownKey == null ? null : "";
            }

            Screen draw = target ?? new Screen();   // going idle: clear what we drew, once
            string key = draw.Key();
            bool changed = key != shownKey || IcpDevice.InitWanted;
            if (changed && target != null && !string.IsNullOrEmpty(shownKey) && !_urgent && !_alarm && !IcpDevice.InitWanted
                && (DateTime.UtcNow - lastSend).TotalSeconds < Calm) continue;
            _urgent = false;
            if (changed || (target != null && (DateTime.UtcNow - lastSend).TotalSeconds > Resend))
            {
                string error;
                DateTime started = DateTime.UtcNow;
                bool sent = device.SendFrame(draw.Render(), out error);
                double took = (DateTime.UtcNow - started).TotalSeconds;
                if (took > 0.5) Log.Write("The ICP took " + took.ToString("0.0") + " s to accept a frame");
                if (_alarm && sent)
                {
                    if (alarmFrames == 0) alarmSince = started;
                    alarmFrames++; alarmTotal += took; alarmSlowest = Math.Max(alarmSlowest, took);
                }
                if (sent)
                {
                    lastSend = DateTime.UtcNow;
                    shownKey = target == null ? null : key;
                }
                else
                {
                    Log.Write(error);
                    lock (_gate) _deviceStatus = error;
                    device.Dispose();
                    device = null;
                    if (target == null) shownKey = null;
                }
            }
            if (_stop && shownKey == null) break;
        }
        if (device != null) device.Dispose();
    }

    protected override void ExitThreadCore()
    {
        _stop = true;
        _wake.Set();
        try { if (_udp != null) _udp.Close(); } catch { }
        _writer.Join(1500);
        _uiTimer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        Log.Write("Stopped");
        base.ExitThreadCore();
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--preview")
        {
            var lines = new List<string>();
            for (int i = 2; i < args.Length; i++) lines.Add(args[i]);
            Screen screen = Screen.Of(lines.ToArray());
            screen.Mask[0] = "111111";
            screen.SavePreview(args[1]);
            return 0;
        }
        if (args.Length >= 1 && args[0] == "--test")
        {
            string message;
            using (IcpDevice device = IcpDevice.TryOpen(out message))
            {
                Log.Write("Test: " + message);
                if (device == null) return 1;
                var lines = new List<string>();
                for (int i = 1; i < args.Length; i++) lines.Add(args[i]);
                if (lines.Count == 0) lines.AddRange(new[] { "ICP BRIDGE", "", "TEST " + DateTime.Now.ToString("HH:mm:ss") });
                string error;
                bool sent = device.SendFrame(Screen.Of(lines.ToArray()).Render(), out error);
                Log.Write(sent ? "Test: frame sent" : "Test: " + error);
                return sent ? 0 : 2;
            }
        }

        bool first;
        using (var mutex = new Mutex(true, "IcpBridge.SingleInstance", out first))
        {
            if (!first) return 0;
            Application.EnableVisualStyles();
            Application.Run(new Bridge());
        }
        return 0;
    }
}
