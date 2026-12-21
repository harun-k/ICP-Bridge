// The ICP Bridge window: status with a live copy of the ICP screen, setup, saved frequencies, text style.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

// Picks a button, an aircraft and one of that aircraft's controls.
sealed class ControlDialog : Form
{
    readonly string _root;
    readonly ComboBox _button = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly ComboBox _aircraft = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    readonly TextBox _search = new TextBox();
    readonly ListBox _list = new ListBox { IntegralHeight = false };
    readonly Label _count = new Label();
    readonly List<string[]> _profiles;
    List<CockpitControl> _all = new List<CockpitControl>();
    public CockpitControl Chosen;

    public ControlDialog(string root, string flown)
    {
        _root = root;
        Text = "Put a cockpit control on a button";
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(600, 470);

        Controls.Add(new Label { Text = "ICP button", Location = new Point(14, 17), Size = new Size(80, 20) });
        _button.Location = new Point(96, 14); _button.Size = new Size(150, 23);
        foreach (int button in Jobs.Buttons) _button.Items.Add(Dcs.ButtonLabel(button));
        _button.SelectedIndex = 0;
        Controls.Add(_button);

        Controls.Add(new Label { Text = "Aircraft", Location = new Point(270, 17), Size = new Size(54, 20) });
        _aircraft.Location = new Point(326, 14); _aircraft.Size = new Size(260, 23);
        _profiles = Dcs.Profiles(root);
        foreach (string[] p in _profiles) _aircraft.Items.Add(p[0] == p[1] ? p[0] : p[0] + "  (" + p[1] + ")");
        Controls.Add(_aircraft);

        Controls.Add(new Label { Text = "Find", Location = new Point(14, 51), Size = new Size(80, 20) });
        _search.Location = new Point(96, 48); _search.Size = new Size(300, 23);
        Controls.Add(_search);
        _count.Location = new Point(406, 51); _count.Size = new Size(180, 20);
        Controls.Add(_count);

        _list.Location = new Point(14, 82); _list.Size = new Size(572, 340);
        Controls.Add(_list);

        var ok = new Button { Text = "Use this control", Location = new Point(366, 432), Size = new Size(130, 28) };
        var cancel = new Button { Text = "Cancel", Location = new Point(506, 432), Size = new Size(80, 28), DialogResult = DialogResult.Cancel };
        Controls.Add(ok); Controls.Add(cancel);
        CancelButton = cancel;
        Controls.Add(new Label { Text = "The names are the ones in DCS's own control options.", Location = new Point(14, 438), Size = new Size(340, 20) });

        _aircraft.SelectedIndexChanged += delegate { LoadList(); };
        _search.TextChanged += delegate { Filter(); };
        _list.DoubleClick += delegate { Accept(); };
        ok.Click += delegate { Accept(); };
        int first = 0;
        for (int i = _profiles.Count - 1; i >= 0; i--) if (Dcs.Matches(_profiles[i][0], flown)) first = i;     // the aircraft being flown, when there is one
        if (_aircraft.Items.Count > 0) _aircraft.SelectedIndex = first; else _count.Text = "No aircraft found";
    }

    void LoadList()
    {
        string[] p = _profiles[_aircraft.SelectedIndex];
        Cursor = Cursors.WaitCursor;
        string error;
        _all = Dcs.Controls(_root, p[0], p[1], out error);
        Cursor = Cursors.Default;
        Filter();
        if (error != null && _all.Count == 0) _count.Text = "Could not read this list";
    }

    void Filter()
    {
        string[] words = _search.Text.Trim().ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (CockpitControl control in _all)
        {
            string text = control.ToString().ToLowerInvariant();
            bool match = true;
            foreach (string word in words) if (!text.Contains(word)) { match = false; break; }
            if (match) _list.Items.Add(control);
        }
        _list.EndUpdate();
        _count.Text = _list.Items.Count + " of " + _all.Count + " controls";
    }

    void Accept()
    {
        var control = _list.SelectedItem as CockpitControl;
        if (control == null) return;
        control.Button = Jobs.Buttons[_button.SelectedIndex];
        Chosen = control;
        DialogResult = DialogResult.OK;
        Close();
    }
}

sealed class MainForm : Form
{
    readonly Bridge _bridge;
    readonly Settings _settings;
    readonly Timer _timer = new Timer { Interval = 200 };

    // status
    readonly PictureBox _preview = new PictureBox();
    readonly Label _icp = new Label(), _dcs = new Label(), _page = new Label();
    string _previewKey;

    // setup
    readonly ListView _folders = new ListView();
    readonly Label _setupResult = new Label();
    readonly TextBox _clashes = new TextBox();
    readonly CheckBox _autostart = new CheckBox(), _dump = new CheckBox();

    public MainForm(Bridge bridge)
    {
        _bridge = bridge;
        _settings = bridge.Settings;
        Text = "ICP Bridge " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        Font = new Font("Segoe UI", 9f);
        ClientSize = new Size(640, 470);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

        var tabs = new TabControl { Dock = DockStyle.Fill };
        // in the order they are used: what it shows, the buttons, the lists, the warnings, the look, and the one-time set-up
        TabPage setup = SetupTab();
        tabs.TabPages.Add(StatusTab());
        tabs.TabPages.Add(ButtonsTab());
        tabs.TabPages.Add(FrequenciesTab());
        tabs.TabPages.Add(AlertsTab());
        tabs.TabPages.Add(TextTab());
        tabs.TabPages.Add(setup);
        Controls.Add(tabs);
        if (_settings.FirstRun) tabs.SelectedTab = setup;       // a first run starts where the export script is installed

        _timer.Tick += delegate { RefreshStatus(); };
        _timer.Start();
        RefreshFolders();
        RefreshStatus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // closing the window keeps ICP Bridge running in the tray
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    // test hook: saves a picture of each tab next to the exe (window-1.png ...)
    public void SaveShots()
    {
        var tabs = (TabControl)Controls[0];
        for (int i = 0; i < tabs.TabPages.Count; i++)
        {
            tabs.SelectedIndex = i;
            RefreshStatus();
            Refresh();
            using (var bitmap = new Bitmap(Width, Height))
            {
                DrawToBitmap(bitmap, new Rectangle(0, 0, Width, Height));
                bitmap.Save(Path.Combine(AppFolder, "window-" + (i + 1) + ".png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }
        tabs.SelectedIndex = 0;
    }

    static Label Text_(string text, int x, int y, int width, int height)
    {
        return new Label { Text = text, Location = new Point(x, y), Size = new Size(width, height) };
    }

    static Button Button_(string text, int x, int y, int width, EventHandler click)
    {
        var button = new Button { Text = text, Location = new Point(x, y), Size = new Size(width, 28) };
        button.Click += click;
        return button;
    }

    // ---- Buttons -----------------------------------------------------------------------------

    readonly Dictionary<int, ComboBox> _jobBoxes = new Dictionary<int, ComboBox>();
    readonly Label _jobResult = new Label();
    readonly ListBox _controlList = new ListBox();

    TabPage ButtonsTab()
    {
        var tab = new TabPage("Buttons");
        tab.Controls.Add(Text_("What each ICP button does, in every aircraft but the F-16. COM1, COM2 and the keypad (numbers, RCL, ENTR) tune the radios "
            + "and are not listed. While you type a frequency, LIST and RTN serve the typing.", 14, 8, 606, 32));
        for (int i = 0; i < Jobs.Buttons.Length; i++)
        {
            int button = Jobs.Buttons[i];
            int x = i < 7 ? 14 : 326, y = 44 + (i < 7 ? i : i - 7) * 27;
            tab.Controls.Add(Text_(Dcs.ButtonLabel(button), x, y + 4, 86, 20));
            var box = new ComboBox { Location = new Point(x + 88, y), Size = new Size(206, 23), DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 260 };
            foreach (string title in Jobs.Titles) box.Items.Add(title);
            _jobBoxes[button] = box;
            tab.Controls.Add(box);
        }
        LoadJobs();
        tab.Controls.Add(Button_("Save", 14, 238, 100, delegate { SaveJobs(); }));
        tab.Controls.Add(Button_("Back to standard", 124, 238, 140, delegate
        {
            foreach (int button in Jobs.Buttons) _jobBoxes[button].SelectedIndex = Array.IndexOf(Jobs.Ids, Jobs.Default(button));
            _jobResult.Text = "Standard set. Press Save to keep it.";
        }));
        _jobResult.Location = new Point(276, 244); _jobResult.Size = new Size(344, 20);
        tab.Controls.Add(_jobResult);

        tab.Controls.Add(Text_("Cockpit controls. A button can also work any switch or key of one aircraft, picked from that aircraft's own control list. "
            + "The script works it, so nothing is bound in DCS. In that aircraft the button then does this instead of the function above.", 14, 272, 606, 50));
        _controlList.Location = new Point(14, 326); _controlList.Size = new Size(480, 104); _controlList.IntegralHeight = false;
        tab.Controls.Add(_controlList);
        tab.Controls.Add(Button_("Add...", 504, 326, 116, delegate { AddControl(); }));
        tab.Controls.Add(Button_("Remove", 504, 358, 116, delegate
        {
            var chosen = _controlList.SelectedItem as ControlRow;
            if (chosen == null) return;
            _settings.Controls.Remove(chosen.Control);
            _bridge.ApplySettings();
            ShowControls();
        }));
        ShowControls();
        return tab;
    }

    sealed class ControlRow
    {
        public CockpitControl Control;
        public override string ToString() { return Dcs.ButtonLabel(Control.Button) + "  in the " + Control.Mod + ":   " + Control.Title; }
    }

    void ShowControls()
    {
        _controlList.Items.Clear();
        foreach (CockpitControl control in _settings.Controls) _controlList.Items.Add(new ControlRow { Control = control });
    }

    void AddControl()
    {
        string root = Dcs.InstallFolder();
        if (root == null)
        {
            MessageBox.Show(this, "ICP Bridge could not find where DCS is installed, so it cannot read the aircraft's control lists.\r\n\r\n"
                + "Fly any mission once with ICP Bridge running: the game then tells it where it is.", "ICP Bridge");
            return;
        }
        using (var dialog = new ControlDialog(root, _bridge.Aircraft))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Chosen == null) return;
            CockpitControl chosen = dialog.Chosen;
            _settings.Controls.RemoveAll(delegate(CockpitControl c) { return c.Button == chosen.Button && c.Mod == chosen.Mod; });
            _settings.Controls.Add(chosen);
            _bridge.ApplySettings();
            ShowControls();
        }
    }

    void LoadJobs()
    {
        foreach (int button in Jobs.Buttons)
            _jobBoxes[button].SelectedIndex = Math.Max(0, Array.IndexOf(Jobs.Ids, _settings.Jobs[button]));
    }

    void SaveJobs()
    {
        foreach (int button in Jobs.Buttons) _settings.Jobs[button] = Jobs.Ids[Math.Max(0, _jobBoxes[button].SelectedIndex)];
        _bridge.ApplySettings();
        RefreshClashes();
        _jobResult.Text = "Saved. The buttons work this way from now on.";
    }
    // ---- Alerts ------------------------------------------------------------------------------

    TabPage AlertsTab()
    {
        var tab = new TabPage("Alerts");
        tab.Controls.Add(Text_("When your aircraft's radar warning receiver reports a threat, the ICP shows a warning over whatever is on it.", 14, 14, 606, 20));

        var alerts = new CheckBox { Text = "Show these warnings", Location = new Point(14, 44), Size = new Size(300, 22), Checked = _settings.Alerts };
        alerts.CheckedChanged += delegate { _settings.Alerts = alerts.Checked; _bridge.ApplySettings(); };
        tab.Controls.Add(alerts);

        var bold = new Font(Font, FontStyle.Bold);
        tab.Controls.Add(new Label { Text = "RADAR LOCK", Font = bold, Location = new Point(14, 88), Size = new Size(130, 20) });
        tab.Controls.Add(Text_("A radar is locked on to you. The words blink on the third line; the rest of the screen stays readable.", 14, 110, 606, 20));
        tab.Controls.Add(Text_("Blinks", 14, 140, 60, 20));
        var locked = new ComboBox { Location = new Point(80, 136), Size = new Size(190, 23), DropDownStyle = ComboBoxStyle.DropDownList };
        tab.Controls.Add(locked);

        tab.Controls.Add(new Label { Text = "MISSILE LAUNCH", Font = bold, Location = new Point(14, 186), Size = new Size(130, 20) });
        tab.Controls.Add(Text_("A radar is guiding a missile at you. The words take the whole screen in large letters until the signal stops.", 14, 208, 606, 20));
        tab.Controls.Add(Text_("Blinks", 14, 238, 60, 20));
        var launch = new ComboBox { Location = new Point(80, 234), Size = new Size(190, 23), DropDownStyle = ComboBoxStyle.DropDownList };
        tab.Controls.Add(launch);

        foreach (string title in Flash.Titles) { launch.Items.Add(title); locked.Items.Add(title); }
        launch.SelectedIndex = Math.Max(0, Array.IndexOf(Flash.Ids, _settings.FlashLaunch));
        locked.SelectedIndex = Math.Max(0, Array.IndexOf(Flash.Ids, _settings.FlashLock));
        launch.SelectedIndexChanged += delegate { _settings.FlashLaunch = Flash.Ids[launch.SelectedIndex]; _bridge.ApplySettings(); };
        locked.SelectedIndexChanged += delegate { _settings.FlashLock = Flash.Ids[locked.SelectedIndex]; _bridge.ApplySettings(); };

        tab.Controls.Add(Button_("Show me on the ICP", 14, 284, 160, delegate { _bridge.ShowAlerts(); }));
        tab.Controls.Add(Text_("Four seconds of radar lock, then five of missile launch. Needs no DCS.", 186, 290, 434, 20));

        tab.Controls.Add(Text_("Heat-seeking missiles give no radar signal and are not seen. A server that switches sensor export off gives no warnings. "
            + "Only the letters light up: the screen is never lit as a whole, which this display does not take well.", 14, 340, 606, 54));
        return tab;
    }

    // ---- Frequencies -------------------------------------------------------------------------

    readonly TextBox[] _savedName = new TextBox[9], _savedMhz = new TextBox[9];
    readonly Label _savedResult = new Label();

    TabPage FrequenciesTab()
    {
        var tab = new TabPage("Frequencies") { Padding = new Padding(10) };
        tab.Controls.Add(Text_("Saved frequencies. Tune one with COM1 or COM2, LIST and its number, or with a Next / Previous button.", 14, 14, 606, 18));
        tab.Controls.Add(Text_("Name (up to 9 letters)", 50, 44, 160, 18));
        tab.Controls.Add(Text_("MHz", 220, 44, 80, 18));
        for (int i = 0; i < 9; i++)
        {
            int y = 66 + i * 30;
            tab.Controls.Add(Text_((i + 1).ToString(), 24, y + 3, 20, 20));
            _savedName[i] = new TextBox { Location = new Point(50, y), Size = new Size(150, 23), MaxLength = 9, CharacterCasing = CharacterCasing.Upper };
            _savedMhz[i] = new TextBox { Location = new Point(220, y), Size = new Size(90, 23), MaxLength = 8 };
            _savedName[i].Text = _settings.SavedNames[i];
            _savedMhz[i].Text = _settings.SavedKhz[i] > 0 ? (_settings.SavedKhz[i] / 1000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "";
            tab.Controls.Add(_savedName[i]);
            tab.Controls.Add(_savedMhz[i]);
        }
        tab.Controls.Add(Button_("Save", 50, 344, 100, delegate { SaveFrequencies(); }));
        _savedResult.Location = new Point(164, 350); _savedResult.Size = new Size(450, 40);
        tab.Controls.Add(_savedResult);
        return tab;
    }

    void SaveFrequencies()
    {
        var bad = new List<string>();
        for (int i = 0; i < 9; i++)
        {
            string text = _savedMhz[i].Text.Trim().Replace(',', '.');
            int khz = 0;
            if (text != "")
            {
                double mhz;
                if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mhz) && mhz >= 30 && mhz < 400)
                    khz = (int)Math.Round(mhz * 1000);
                else { bad.Add((i + 1).ToString()); continue; }
            }
            _settings.SavedNames[i] = _savedName[i].Text.Trim().Replace("|", "");
            _settings.SavedKhz[i] = khz;
        }
        _bridge.ApplySettings();
        _savedResult.Text = bad.Count == 0 ? "Saved." : "Saved, except line " + string.Join(", ", bad.ToArray()) + ": a frequency must be between 30 and 400 MHz.";
    }

    // ---- Status ------------------------------------------------------------------------------

    TabPage StatusTab()
    {
        var tab = new TabPage("Status") { Padding = new Padding(10) };
        _preview.Location = new Point(14, 14);
        _preview.Size = new Size(IcpDevice.Width * 3, IcpDevice.Height * 3);
        _preview.BorderStyle = BorderStyle.FixedSingle;
        _preview.BackColor = Color.FromArgb(10, 20, 10);
        tab.Controls.Add(_preview);
        tab.Controls.Add(Text_("What the ICP screen shows now. Blank means ICP Bridge is leaving the screen alone.", 14, 216, 600, 18));

        tab.Controls.Add(Text_("ICP", 14, 250, 70, 20));
        _icp.Location = new Point(90, 250); _icp.Size = new Size(520, 20);
        tab.Controls.Add(Text_("DCS", 14, 276, 70, 20));
        _dcs.Location = new Point(90, 276); _dcs.Size = new Size(520, 20);
        tab.Controls.Add(Text_("Shows", 14, 302, 70, 20));
        _page.Location = new Point(90, 302); _page.Size = new Size(520, 20);
        tab.Controls.Add(_icp); tab.Controls.Add(_dcs); tab.Controls.Add(_page);

        tab.Controls.Add(Button_("Show test screen", 14, 344, 140, delegate { _bridge.ShowTest(); }));
        tab.Controls.Add(Button_("Open log", 164, 344, 100, delegate { Open(Path.Combine(AppFolder, "IcpBridge.log")); }));
        tab.Controls.Add(Button_("Open dumps folder", 274, 344, 150, delegate
        {
            List<string> folders = Dcs.UserFolders();
            if (folders.Count > 0) Open(Path.Combine(folders[0], "Logs"));
        }));
        tab.Controls.Add(Text_("When something looks wrong, the log and the dump of that aircraft are the two files to send along.", 14, 384, 606, 20));
        return tab;
    }

    static string AppFolder { get { return Store.Folder; } }

    static void Open(string path)
    {
        try { if (File.Exists(path) || Directory.Exists(path)) Process.Start(path); } catch { }
    }

    void RefreshStatus()
    {
        if (!Visible) return;
        string icp, dcs, page;
        Screen screen;
        _bridge.GetStatus(out icp, out dcs, out page, out screen);
        _icp.Text = icp;
        _dcs.Text = dcs;
        _page.Text = page;
        string key = screen == null ? "" : screen.Key();
        if (key != _previewKey)
        {
            _previewKey = key;
            Image old = _preview.Image;
            _preview.Image = (screen ?? new Screen()).ToBitmap(3);
            if (old != null) old.Dispose();
        }
    }

    // ---- Setup -------------------------------------------------------------------------------

    TabPage SetupTab()
    {
        var tab = new TabPage("Setup");
        tab.Controls.Add(Text_("DCS reads the export script from your Saved Games folder. Nothing is put in the DCS install folder, "
            + "so the integrity check is not affected.", 14, 12, 600, 34));
        _folders.Location = new Point(14, 52); _folders.Size = new Size(606, 96);
        _folders.View = View.Details; _folders.FullRowSelect = true; _folders.HideSelection = false; _folders.MultiSelect = false;
        _folders.Columns.Add("DCS folder in Saved Games", 400);
        _folders.Columns.Add("Export script", 180);
        tab.Controls.Add(_folders);
        tab.Controls.Add(Button_("Install", 14, 156, 110, delegate { Run(true); }));
        tab.Controls.Add(Button_("Remove", 134, 156, 110, delegate { Run(false); }));
        _setupResult.Location = new Point(254, 156); _setupResult.Size = new Size(366, 44);
        tab.Controls.Add(_setupResult);

        // ICP buttons bound in DCS as well: read from DCS's binding files, nothing is changed
        tab.Controls.Add(Text_("ICP buttons that ICP Bridge uses and that are also bound in DCS (such a press does two things):", 14, 208, 606, 18));
        _clashes.Location = new Point(14, 228); _clashes.Size = new Size(606, 70);
        _clashes.Multiline = true; _clashes.ReadOnly = true; _clashes.ScrollBars = ScrollBars.Vertical;
        tab.Controls.Add(_clashes);
        _folders.SelectedIndexChanged += delegate { RefreshClashes(); };

        _autostart.Text = "Start ICP Bridge with Windows";
        _autostart.Location = new Point(14, 308); _autostart.Size = new Size(400, 22);
        _autostart.Checked = Dcs.StartsWithWindows;
        _autostart.CheckedChanged += delegate { Dcs.StartsWithWindows = _autostart.Checked; };
        tab.Controls.Add(_autostart);

        _dump.Text = "Write display dumps during flights (small text files in Saved Games\\DCS\\Logs)";
        _dump.Location = new Point(14, 334); _dump.Size = new Size(600, 22);
        _dump.Checked = _settings.Dump;
        _dump.CheckedChanged += delegate { _settings.Dump = _dump.Checked; _bridge.ApplySettings(); };
        tab.Controls.Add(_dump);

        tab.Controls.Add(Text_("ICP Bridge has to be running while you fly. In the F-16C it leaves the screen to SimAppPro. "
            + "A server that switches exports off will leave the screen blank.", 14, 370, 606, 36));
        return tab;
    }

    void RefreshClashes()
    {
        if (_folders.SelectedItems.Count == 0) { _clashes.Text = ""; return; }
        List<string> lines = Dcs.Clashes(_folders.SelectedItems[0].Text, _settings);
        _clashes.Text = lines.Count == 0
            ? "None."
            : string.Join("\r\n", lines.ToArray()) + "\r\nTo clear one: DCS, Options, Controls, that aircraft, the ICP's column.";
    }

    void RefreshFolders()
    {
        string selected = _folders.SelectedItems.Count > 0 ? _folders.SelectedItems[0].Text : null;
        _folders.Items.Clear();
        foreach (string folder in Dcs.UserFolders())
        {
            var item = new ListViewItem(folder);
            item.SubItems.Add(Dcs.IsInstalled(folder) ? "Installed" : "Not installed");
            _folders.Items.Add(item);
            if (folder == selected) item.Selected = true;
        }
        if (_folders.Items.Count > 0 && _folders.SelectedItems.Count == 0) _folders.Items[0].Selected = true;
        if (_folders.Items.Count == 0) _setupResult.Text = "No DCS folder found in Saved Games. Start DCS once, then come back.";
        RefreshClashes();
    }

    void Run(bool install)
    {
        if (_folders.SelectedItems.Count == 0) return;
        string folder = _folders.SelectedItems[0].Text;
        try { _setupResult.Text = install ? Dcs.Install(folder, _settings) : Dcs.Remove(folder); }
        catch (Exception e) { _setupResult.Text = "That did not work: " + e.Message; }
        RefreshFolders();
    }

    // ---- Text --------------------------------------------------------------------------------
    // Every control here changes the sample at once, and the ICP too. A control that has no effect with the
    // chosen font is greyed out, and no setting can push a letter out of its place on the screen.

    readonly PictureBox _sample = new PictureBox();
    readonly ComboBox _font = new ComboBox(), _columns = new ComboBox();
    readonly NumericUpDown _size = new NumericUpDown(), _nudgeX = new NumericUpDown(), _nudgeY = new NumericUpDown(), _margin = new NumericUpDown();
    readonly CheckBox _bold = new CheckBox();
    readonly Label _sizeLabel = new Label(), _sizeUnit = new Label(), _fontNote = new Label();
    bool _loadingText;

    // the screen as it looks in flight
    static Screen SampleScreen()
    {
        return Screen.Of(
            Row("COM1 305.000", "12:34:56"),
            Row("COM2 127.500", "T 01:23"),
            "",
            Row("FUEL 10570", "TIME 1+46"),
            Row("RPM 87 88", "EGT 665 670"));
    }

    // one part at the left end of the line, the other at the right end, as the DCS script lays them out
    static string Row(string left, string right)
    {
        return left.PadRight(Screen.Columns - right.Length) + right;
    }

    TabPage TextTab()
    {
        var tab = new TabPage("Text");
        _sample.Location = new Point(14, 14);
        _sample.Size = new Size(IcpDevice.Width * 3, IcpDevice.Height * 3);
        _sample.BorderStyle = BorderStyle.FixedSingle;
        tab.Controls.Add(_sample);
        tab.Controls.Add(Text_("The ICP screen, dot for dot. Every change below shows here and on the ICP straight away.", 14, 216, 606, 18));

        tab.Controls.Add(Text_("Lettering", 14, 250, 110, 20));
        _font.Location = new Point(130, 246); _font.Size = new Size(230, 23); _font.DropDownStyle = ComboBoxStyle.DropDownList;
        foreach (string name in Screen.FixedFonts()) _font.Items.Add(name);

        tab.Controls.Add(_font);
        _fontNote.Location = new Point(376, 250); _fontNote.Size = new Size(244, 20);
        tab.Controls.Add(_fontNote);

        _sizeLabel.Text = "Letter height"; _sizeLabel.Location = new Point(14, 284); _sizeLabel.Size = new Size(110, 20);
        tab.Controls.Add(_sizeLabel);
        _size.Location = new Point(130, 281); _size.Size = new Size(60, 23); _size.Minimum = 7; _size.Maximum = 11;
        tab.Controls.Add(_size);
        _sizeUnit.Text = "pixels"; _sizeUnit.Location = new Point(198, 284); _sizeUnit.Size = new Size(60, 20);
        tab.Controls.Add(_sizeUnit);
        _bold.Text = "Bold"; _bold.Location = new Point(270, 282); _bold.Size = new Size(80, 22);
        tab.Controls.Add(_bold);

        tab.Controls.Add(Text_("Letters per line", 14, 318, 110, 20));
        _columns.Location = new Point(130, 314); _columns.Size = new Size(230, 23); _columns.DropDownStyle = ComboBoxStyle.DropDownList;
        _columns.Items.Add("24 (standard)"); _columns.Items.Add("25 (closer together)");
        tab.Controls.Add(_columns);
        tab.Controls.Add(Text_("Empty edge", 376, 318, 100, 20));
        _margin.Location = new Point(480, 315); _margin.Size = new Size(50, 23); _margin.Minimum = 0; _margin.Maximum = Screen.MaxMargin;
        tab.Controls.Add(_margin);
        tab.Controls.Add(Text_("pixels", 536, 318, 80, 20));

        tab.Controls.Add(Text_("Move letters", 14, 352, 110, 20));
        _nudgeX.Location = new Point(130, 349); _nudgeX.Size = new Size(50, 23); _nudgeX.Minimum = -3; _nudgeX.Maximum = 3;
        tab.Controls.Add(_nudgeX);
        tab.Controls.Add(Text_("right", 184, 352, 40, 20));
        _nudgeY.Location = new Point(230, 349); _nudgeY.Size = new Size(50, 23); _nudgeY.Minimum = -3; _nudgeY.Maximum = 3;
        tab.Controls.Add(_nudgeY);
        tab.Controls.Add(Text_("down, in pixels (they stop at the edge of their place)", 284, 352, 336, 20));

        // two ready-made placements
        tab.Controls.Add(Button_("Exactly as the F-16", 14, 392, 150, delegate { Preset(25, 0); }));
        tab.Controls.Add(Button_("Back to standard", 174, 392, 150, delegate { Preset(24, 3); }));
        tab.Controls.Add(Text_("Standard: 24 letters, edge of 3. F-16: 25 letters, no edge, every dot where SimAppPro puts it.", 336, 390, 290, 34));

        EventHandler changed = delegate { if (!_loadingText) { ReadText(); ApplyText(); } };
        _font.SelectedIndexChanged += changed;
        _bold.CheckedChanged += changed;
        _size.ValueChanged += changed;
        _columns.SelectedIndexChanged += changed;
        _nudgeX.ValueChanged += changed;
        _nudgeY.ValueChanged += changed;
        _margin.ValueChanged += changed;
        LoadText();
        ShowSample();
        return tab;
    }

    void Preset(int columns, int margin)
    {
        var standard = new TextStyle();
        TextStyle text = _settings.Text;
        text.Font = Screen.DedAvailable ? Screen.Ded : Screen.BuiltIn;
        text.Size = standard.Size; text.Bold = standard.Bold; text.Columns = columns; text.Margin = margin; text.NudgeX = 0; text.NudgeY = 0;
        LoadText();
        ApplyText();
    }

    // letter height and bold mean nothing to the F-16 lettering, which has one size
    void ShowWhatApplies()
    {
        string font = _font.SelectedItem as string;
        bool fixedSize = font == Screen.Ded;
        _size.Enabled = _bold.Enabled = _sizeLabel.Enabled = _sizeUnit.Enabled = !fixedSize;
        _fontNote.Text = fixedSize ? "The F-16's own letters: one size, no bold."
            : Screen.DedAvailable ? "" : "The F-16 letters need SimAppPro on this PC.";
    }

    void LoadText()
    {
        TextStyle text = _settings.Text;
        _loadingText = true;
        _font.SelectedItem = text.Font;
        ShowWhatApplies();
        _bold.Checked = text.Bold;
        _size.Value = Math.Min(_size.Maximum, Math.Max(_size.Minimum, text.Size));
        _columns.SelectedIndex = text.Columns == 25 ? 1 : 0;
        _nudgeX.Value = Math.Min(3, Math.Max(-3, text.NudgeX));
        _nudgeY.Value = Math.Min(3, Math.Max(-3, text.NudgeY));
        _margin.Value = Math.Min(Screen.MaxMargin, Math.Max(0, text.Margin));
        _loadingText = false;
    }

    void ReadText()
    {
        TextStyle text = _settings.Text;
        if (_font.SelectedItem != null) text.Font = (string)_font.SelectedItem;
        _loadingText = true;        // the size limits depend on the font
        ShowWhatApplies();
        _size.Value = Math.Min(_size.Maximum, Math.Max(_size.Minimum, _size.Value));
        _loadingText = false;
        text.Bold = _bold.Checked;
        text.Size = (int)_size.Value;
        text.Columns = _columns.SelectedIndex == 1 ? 25 : 24;
        text.NudgeX = (int)_nudgeX.Value;
        text.NudgeY = (int)_nudgeY.Value;
        text.Margin = (int)_margin.Value;
    }

    // the new style is saved, drawn in the sample and shown on the ICP for a few seconds
    void ApplyText()
    {
        _bridge.ApplySettings();
        _previewKey = null;     // the status picture is drawn again in the new style
        ShowSample();
        _bridge.ShowFor(SampleScreen(), 20);
    }

    void ShowSample()
    {
        Image old = _sample.Image;
        _sample.Image = SampleScreen().ToBitmap(3);
        if (old != null) old.Dispose();
    }
}
