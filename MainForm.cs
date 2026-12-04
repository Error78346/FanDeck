using System.Diagnostics;

namespace FanDeck;

static class Theme
{
    public static readonly Color Bg = Color.FromArgb(24, 25, 28);
    public static readonly Color Panel = Color.FromArgb(34, 36, 40);
    public static readonly Color Grid = Color.FromArgb(52, 55, 61);
    public static readonly Color Text = Color.FromArgb(230, 231, 234);
    public static readonly Color Dim = Color.FromArgb(140, 144, 152);
    public static readonly Color Accent = Color.FromArgb(77, 166, 255);
    public static readonly Color Warn = Color.FromArgb(255, 150, 70);
    public static readonly Color Bad = Color.FromArgb(255, 90, 90);
}

/// <summary>One card per controllable fan header.</summary>
class FanRow : Panel
{
    readonly FanChannel _fan;
    readonly FanSetting _s;
    readonly HardwareService _hw;
    readonly Action _save;

    readonly TextBox _name = new();
    readonly Label _rpm = new(), _pct = new(), _fixedLbl = new();
    readonly ComboBox _mode = new(), _source = new();
    readonly TrackBar _slider = new();
    readonly CurveEditor _curve = new();

    public FanRow(FanChannel fan, FanSetting s, HardwareService hw, Action save)
    {
        _fan = fan; _s = s; _hw = hw; _save = save;
        BackColor = Theme.Panel; Height = 150; Margin = new Padding(0, 0, 0, 8);
        Padding = new Padding(10);

        _name.Text = s.Nickname ?? fan.DefaultName;
        _name.SetBounds(10, 10, 170, 24);
        _name.BorderStyle = BorderStyle.None; _name.BackColor = Theme.Panel; _name.ForeColor = Theme.Text;
        _name.Font = new Font("Segoe UI Semibold", 11f);
        _name.Leave += (_, _) => { s.Nickname = _name.Text == fan.DefaultName ? null : _name.Text; save(); };

        Style(_rpm, 10, 38, 170, new Font("Segoe UI", 18f), Theme.Text);
        Style(_pct, 10, 74, 170, new Font("Segoe UI", 9f), Theme.Dim);

        _mode.DropDownStyle = ComboBoxStyle.DropDownList;
        _mode.Items.AddRange(new object[] { "BIOS (auto)", "Fixed speed", "Curve" });
        _mode.SetBounds(10, 104, 160, 24);
        _mode.SelectedIndex = (int)s.Mode;
        _mode.SelectedIndexChanged += (_, _) => { s.Mode = (FanMode)_mode.SelectedIndex; Layout(); save(); };

        _slider.Minimum = 0; _slider.Maximum = 100; _slider.TickFrequency = 10;
        _slider.Value = (int)Math.Clamp(s.FixedPercent, 0, 100);
        _slider.BackColor = Theme.Panel;
        _slider.ValueChanged += (_, _) => { s.FixedPercent = _slider.Value; _fixedLbl.Text = $"{_slider.Value}%"; save(); };
        Style(_fixedLbl, 0, 0, 60, new Font("Segoe UI", 14f), Theme.Accent);
        _fixedLbl.Text = $"{_slider.Value}%";

        _source.DropDownStyle = ComboBoxStyle.DropDownList;
        foreach (var t in hw.Temps) _source.Items.Add(t.Label);
        s.SourceId ??= hw.CpuTemp?.Id;
        var idx = hw.Temps.FindIndex(t => t.Id == s.SourceId);
        if (idx >= 0) _source.SelectedIndex = idx;
        _source.SelectedIndexChanged += (_, _) => { s.SourceId = hw.Temps[_source.SelectedIndex].Id; save(); };

        _curve.Points = s.Curve;
        _curve.CurveChanged += save;

        Controls.AddRange(new Control[] { _name, _rpm, _pct, _mode, _slider, _fixedLbl, _source, _curve });
        Resize += (_, _) => Layout();
        Layout();
    }

    static void Style(Label l, int x, int y, int w, Font f, Color c)
    {
        l.SetBounds(x, y, w, (int)(f.Height * 1.3)); l.Font = f; l.ForeColor = c; l.BackColor = Color.Transparent;
    }

    new void Layout()
    {
        int x = 195, w = Math.Max(200, Width - x - 12);
        _slider.Visible = _fixedLbl.Visible = _s.Mode == FanMode.Fixed;
        _source.Visible = _curve.Visible = _s.Mode == FanMode.Curve;
        _slider.SetBounds(x, 50, w - 70, 45);
        _fixedLbl.Location = new Point(x + w - 62, 52);
        _source.SetBounds(x, 10, w, 24);
        _curve.SetBounds(x, 38, w, 102);
    }

    public void RefreshLive()
    {
        var rpm = _fan.Rpm?.Value;
        _rpm.Text = rpm is float r ? $"{r:0} RPM" : "— RPM";
        _rpm.ForeColor = rpm is 0 && _fan.Control.Value > 25 ? Theme.Bad : Theme.Text;
        var who = _fan.Applied == null ? "BIOS" : "FanDeck";
        _pct.Text = $"{_fan.Control.Value ?? 0:0}% duty · {who}";
        if (_curve.Visible)
        {
            _curve.LiveTemp = _hw.ReadTemp(_s.SourceId);
            _curve.Invalidate();
        }
    }
}

public class MainForm : Form
{
    readonly HardwareService _hw;
    readonly AppConfig _cfg;
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    readonly FlowLayoutPanel _list = new();
    readonly Label _status = new(), _banner = new();
    readonly List<FanRow> _rows = new();
    readonly bool _startHidden;
    DateTime _last = DateTime.UtcNow;
    bool _exiting, _dirty;
    int _saveCountdown;

    public MainForm(HardwareService hw, AppConfig cfg, bool startHidden)
    {
        _hw = hw; _cfg = cfg; _startHidden = startHidden;
        Text = "FanDeck"; Width = 720; Height = 760; MinimumSize = new Size(560, 400);
        BackColor = Theme.Bg; ForeColor = Theme.Text; Font = new Font("Segoe UI", 9f);
        Icon = MakeIcon();

        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Bg, Padding = new Padding(14, 10, 14, 0) };
        var title = new Label { Text = "FanDeck", Font = new Font("Segoe UI Semibold", 16f), AutoSize = true, Location = new Point(14, 8) };
        _status.SetBounds(16, 40, 600, 20); _status.ForeColor = Theme.Dim;
        var startup = new CheckBox { Text = "Start with Windows", AutoSize = true, ForeColor = Theme.Dim, Anchor = AnchorStyles.Top | AnchorStyles.Right };
        startup.Location = new Point(Width - 190, 14);
        startup.Checked = Startup.IsEnabled();
        startup.CheckedChanged += (_, _) => { if (!Startup.Set(startup.Checked)) startup.Checked = !startup.Checked; };
        header.Controls.AddRange(new Control[] { title, _status, startup });

        _banner.Dock = DockStyle.Top; _banner.AutoSize = false; _banner.Height = 0;
        _banner.BackColor = Color.FromArgb(70, 45, 20); _banner.ForeColor = Theme.Text;
        _banner.Padding = new Padding(14, 6, 14, 6);

        _list.Dock = DockStyle.Fill; _list.FlowDirection = FlowDirection.TopDown; _list.WrapContents = false;
        _list.AutoScroll = true; _list.Padding = new Padding(14, 8, 14, 8);
        _list.Resize += (_, _) => FitRows();

        var foot = new Label
        {
            Dock = DockStyle.Bottom, Height = 26, ForeColor = Theme.Dim, Padding = new Padding(14, 4, 0, 0),
            Text = "Curve: drag points · double-click to add · right-click to remove.   Closing hides to tray; Exit hands fans back to BIOS.",
        };

        Controls.Add(_list); Controls.Add(foot); Controls.Add(_banner); Controls.Add(header);

        foreach (var fan in hw.Fans)
        {
            var row = new FanRow(fan, cfg.For(fan.Id), hw, MarkDirty);
            _rows.Add(row); _list.Controls.Add(row);
        }
        if (hw.Fans.Count == 0) ShowNoFans();
        CheckConflicts();

        _tray.Icon = Icon; _tray.Text = "FanDeck"; _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowMe();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowMe());
        menu.Items.Add("All fans → BIOS", null, (_, _) => { foreach (var f in cfg.Fans) f.Mode = FanMode.Bios; Rebuild(); MarkDirty(); });
        menu.Items.Add("All fans → 100%", null, (_, _) => { foreach (var f in cfg.Fans) { f.Mode = FanMode.Fixed; f.FixedPercent = 100; } Rebuild(); MarkDirty(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { _exiting = true; Close(); });
        _tray.ContextMenuStrip = menu;

        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    protected override void SetVisibleCore(bool value)
    {
        // Honor --minimized on first show without a flash.
        if (_startHidden && !IsHandleCreated) { CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    void ShowMe() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    void FitRows()
    {
        int w = _list.ClientSize.Width - _list.Padding.Horizontal - (_list.VerticalScroll.Visible ? 0 : 2);
        foreach (var r in _rows) r.Width = w;
    }

    void Rebuild()
    {
        // Simplest way to reflect bulk mode changes in the UI.
        _list.SuspendLayout(); _list.Controls.Clear(); _rows.Clear();
        foreach (var fan in _hw.Fans)
        {
            var row = new FanRow(fan, _cfg.For(fan.Id), _hw, MarkDirty);
            _rows.Add(row); _list.Controls.Add(row);
        }
        FitRows(); _list.ResumeLayout();
    }

    void MarkDirty() { _dirty = true; _saveCountdown = 2; }

    void Tick()
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Clamp((now - _last).TotalSeconds, 0.1, 5);
        _last = now;
        try { _hw.Tick(_cfg, dt); }
        catch (Exception ex) { _status.Text = "Error: " + ex.Message; _status.ForeColor = Theme.Bad; return; }

        var cpu = _hw.CpuTemp?.Sensor.Value;
        _status.ForeColor = _hw.Panic ? Theme.Bad : Theme.Dim;
        _status.Text = $"{_hw.BoardName} · {_hw.SuperIoName ?? "no fan controller found"} · CPU {cpu:0.0} °C"
                       + (_hw.Panic ? $"  ⚠ above {_cfg.PanicTemp:0} °C, all fans 100%" : "");
        var tip = $"FanDeck · CPU {cpu:0} °C";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;

        if (Visible) foreach (var r in _rows) r.RefreshLive();
        if (_dirty && --_saveCountdown <= 0) { _cfg.Save(); _dirty = false; }
    }

    void ShowNoFans()
    {
        string why = !HardwareService.PawnIoInstalled
            ? "No fan controller found: the PawnIO driver isn't installed. Install it (winget install namazso.PawnIO), then restart FanDeck."
            : "No controllable fan headers found on this board's Super I/O chip.";
        SetBanner(why);
    }

    void CheckConflicts()
    {
        var running = HardwareService.ConflictingServices().ToList();
        if (running.Count > 0 && _hw.Fans.Count > 0)
            SetBanner($"MSI software is still running ({string.Join(", ", running)}). It may fight FanDeck for the fans; stop or uninstall MSI Center for reliable control.");
    }

    void SetBanner(string text) { _banner.Text = text; _banner.Height = 44; }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; Hide();
            return;
        }
        _timer.Stop();
        if (_dirty) _cfg.Save();
        _hw.RestoreAll();
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var b = new SolidBrush(Theme.Accent);
            for (int i = 0; i < 3; i++)
            {
                var st = g.Save();
                g.TranslateTransform(16, 16); g.RotateTransform(i * 120);
                g.FillEllipse(b, -4, -15, 10, 15);
                g.Restore(st);
            }
            g.FillEllipse(Brushes.White, 12, 12, 8, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

/// <summary>Elevated autostart via Task Scheduler (a Run key would hit UAC every login).</summary>
static class Startup
{
    const string Task = "FanDeck";

    static (int code, string output) Schtasks(string args)
    {
        var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, o);
    }

    public static bool IsEnabled() => Schtasks($"/Query /TN {Task}").code == 0;

    public static bool Set(bool on)
    {
        var exe = Environment.ProcessPath!;
        var (code, o) = on
            ? Schtasks($"/Create /TN {Task} /TR \"\\\"{exe}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F")
            : Schtasks($"/Delete /TN {Task} /F");
        if (code != 0) MessageBox.Show(o, "FanDeck", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return code == 0;
    }
}
