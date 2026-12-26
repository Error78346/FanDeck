using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace FanDeck;

/// <summary>Meshwerk palette, for the few native bits (tray menu, title bar, icon).</summary>
static class Theme
{
    public static readonly Color Bg = Color.FromArgb(0x1e, 0x1e, 0x1e);
    public static readonly Color Panel = Color.FromArgb(0x26, 0x26, 0x26);
    public static readonly Color Hover = Color.FromArgb(0x3a, 0x3a, 0x3a);
    public static readonly Color Line = Color.FromArgb(0x44, 0x44, 0x44);
    public static readonly Color Text = Color.FromArgb(0xf2, 0xf2, 0xf2);
    public static readonly Color Accent = Color.FromArgb(0x16, 0xa3, 0x4a);
    public static readonly Color AccentHi = Color.FromArgb(0x22, 0xc5, 0x5e);
}

/// <summary>
/// The window + tray. Runs as the signed-in user (no admin); all fan control happens in
/// the FanDeck service, reached over a named pipe. This form just relays JSON both ways.
/// </summary>
public class MainForm : Form
{
    WebView2 _web = NewWeb();
    static WebView2 NewWeb() => new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Bg };
    int _webRestarts;
    DateTime _webRestartWindow = DateTime.UtcNow;
    readonly NotifyIcon _tray = new();
    readonly ContextMenuStrip _menu = new();
    readonly bool _startHidden;
    bool _exiting, _webReady, _updateChecked;

    NamedPipeClientStream? _pipe;
    /// <summary>Outgoing queue for the current connection; null while disconnected.</summary>
    System.Threading.Channels.Channel<string>? _out;

    // cached for the tray
    List<(string id, string name)> _profiles = new();
    string? _activeId, _activeName;
    float? _cpu;

    public MainForm(bool startHidden)
    {
        _startHidden = startHidden;
        Text = "FanDeck"; Width = 1200; Height = 800; MinimumSize = new Size(900, 560);
        BackColor = Theme.Bg; Icon = MakeIcon(); StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(_web);

        _tray.Icon = Icon; _tray.Text = "FanDeck"; _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowMe();
        _menu.Renderer = new ToolStripProfessionalRenderer(new DarkColors()) { RoundedEdges = false };
        _menu.ForeColor = Theme.Text; _menu.BackColor = Theme.Panel;
        _menu.Opening += (_, _) => BuildMenu();
        _tray.ContextMenuStrip = _menu;
        BuildMenu();

        _ = InitWebAsync();
        _ = ConnectLoop();
    }

    // --- window chrome ---------------------------------------------------------

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1, caption = 0x1b1b1b, text = 0xf2f2f2, border = 0x111111;
        DwmSetWindowAttribute(Handle, 20, ref on, 4);      // immersive dark mode
        DwmSetWindowAttribute(Handle, 35, ref caption, 4); // caption colour (Win11)
        DwmSetWindowAttribute(Handle, 36, ref text, 4);
        DwmSetWindowAttribute(Handle, 34, ref border, 4);
    }

    protected override void SetVisibleCore(bool value)
    {
        // Honor --minimized on first show without a flash.
        if (_startHidden && !IsHandleCreated) { CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    public void ShowMe()
    {
        Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    // --- web page --------------------------------------------------------------

    async Task InitWebAsync(int attempt = 0)
    {
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanDeck", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);
            var s = _web.CoreWebView2.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = Debugger.IsAttached;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            _web.CoreWebView2.WebMessageReceived += (_, e) => OnPageMessage(e.WebMessageAsJson);
            _web.CoreWebView2.ProcessFailed += OnWebProcessFailed;
            _web.CoreWebView2.NavigateToString(LoadUi());
        }
        catch (Exception ex)
        {
            // Right after an install the previous instance's browser may still be letting go of
            // the profile folder; give it a moment before giving up.
            if (attempt < 4) { await Task.Delay(1500 * (attempt + 1)); RecreateWeb(attempt + 1); return; }
            MessageBox.Show("FanDeck couldn't start its window (Microsoft Edge WebView2).\n\n" + ex.Message, "FanDeck");
        }
    }

    /// <summary>The page or the whole browser died (seen right after reinstalls): bring it back instead of staying blank.</summary>
    void OnWebProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        BeginInvoke(() =>
        {
            if (DateTime.UtcNow - _webRestartWindow > TimeSpan.FromMinutes(1)) { _webRestartWindow = DateTime.UtcNow; _webRestarts = 0; }
            if (++_webRestarts > 5) return; // something is badly wrong; don't spin
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                _webReady = false;
                try { _web.CoreWebView2.NavigateToString(LoadUi()); return; } catch { }
            }
            RecreateWeb(0);
        });
    }

    void RecreateWeb(int attempt)
    {
        _webReady = false;
        var old = _web;
        _web = NewWeb();
        Controls.Add(_web);
        Controls.Remove(old);
        try { old.Dispose(); } catch { }
        _ = InitWebAsync(attempt);
    }

    static string Res(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("FanDeck.ui." + name)!;
        return new StreamReader(s).ReadToEnd();
    }

    static string LoadUi() => Res("index.html")
        .Replace("<link rel=\"stylesheet\" href=\"styles.css\">", "<style>" + Res("styles.css") + "</style>")
        .Replace("<script src=\"app.js\"></script>", "<script>" + Res("app.js") + "</script>")
        .Replace("<script src=\"screen.js\"></script>", "<script>" + Res("screen.js") + "</script>");

    void PostToPage(string json)
    {
        if (_webReady) _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    void OnPageMessage(string json)
    {
        var m = JsonNode.Parse(json);
        switch ((string?)m?["cmd"])
        {
            case "ready":
                _webReady = true;
                if (!_updateChecked) { _updateChecked = true; _ = CheckUpdate(true); }
                if (_out != null) SendToService(json); else PostOffline();
                break;
            case "startup":
                var on = (bool?)m!["on"] ?? false;
                Startup.Set(on);
                PostToPage(new JsonObject { ["type"] = "startup", ["on"] = Startup.IsEnabled() }.ToJsonString());
                break;
            case "openFolder":
                Directory.CreateDirectory(Path.GetDirectoryName(AppConfig.FilePath)!);
                Process.Start("explorer.exe", Path.GetDirectoryName(AppConfig.FilePath)!);
                break;
            case "startService":
                StartServiceElevated();
                break;
            case "checkUpdate":
                _ = CheckUpdate((bool?)m!["silent"] ?? false);
                break;
            case "installUpdate":
                _ = InstallUpdate();
                break;
            case "skipUpdate":
                if (_update != null) Updater.SkippedVersion = _update.Version;
                break;
            case "openRelease":
                if (_update != null) Process.Start(new ProcessStartInfo(_update.PageUrl) { UseShellExecute = true });
                break;
            default:
                SendToService(json);
                break;
        }
    }

    Updater.Release? _update;

    void PostUpdate(string state, string? error = null, double progress = 0)
    {
        var o = new JsonObject { ["type"] = "update", ["state"] = state, ["current"] = Updater.Current };
        if (_update != null) { o["version"] = _update.Version; o["notes"] = _update.Notes; o["hasInstaller"] = _update.AssetUrl != null; }
        if (error != null) o["error"] = error;
        if (state == "downloading") o["progress"] = progress;
        PostToPage(o.ToJsonString());
    }

    async Task CheckUpdate(bool silent)
    {
        try
        {
            var rel = await Updater.CheckAsync();
            if (rel != null && silent && Updater.SkippedVersion == rel.Version) rel = null;
            _update = rel;
            PostUpdate(rel == null ? "none" : "available");
        }
        catch (Exception ex) { if (!silent) PostUpdate("error", ex.Message); }
    }

    async Task InstallUpdate()
    {
        if (_update == null) return;
        try
        {
            double last = -1;
            await Updater.InstallAsync(_update, p => { if (p - last >= 0.02 || p >= 1) { last = p; BeginInvoke(() => PostUpdate("downloading", null, p)); } });
            PostUpdate("installing");
        }
        catch (Exception ex) { PostUpdate("error", ex is Win32Exception { NativeErrorCode: 1223 } ? "Update cancelled (admin approval declined)." : ex.Message); }
    }

    void PostOffline()
    {
        bool installed = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\FanDeck") != null;
        bool running = false;
        try { using var sc = new System.ServiceProcess.ServiceController("FanDeck"); running = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running; } catch { }
        PostToPage(new JsonObject { ["type"] = "offline", ["installed"] = installed, ["running"] = running }.ToJsonString());
    }

    // --- service connection ----------------------------------------------------

    async Task ConnectLoop()
    {
        while (!_exiting)
        {
            var pipe = new NamedPipeClientStream(".", Engine.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await pipe.ConnectAsync(1500); }
            catch { pipe.Dispose(); await Task.Delay(1500); continue; }

            _pipe = pipe;
            var outQ = System.Threading.Channels.Channel.CreateBounded<string>(new System.Threading.Channels.BoundedChannelOptions(256)
                { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest, SingleReader = true });
            _out = outQ;
            _ = WriteLoop(pipe, outQ); // writes happen off the UI thread, so the window never freezes
            if (_webReady) SendToService("{\"cmd\":\"ready\"}");
            try
            {
                using var r = new StreamReader(pipe, Encoding.UTF8);
                string? line;
                while ((line = await r.ReadLineAsync()) != null)
                    OnServiceMessage(line);
            }
            catch { }
            _out = null;
            outQ.Writer.TryComplete();
            _pipe = null;
            pipe.Dispose();
            if (!_exiting) { PostOffline(); _tray.Text = "FanDeck · service not running"; }
            await Task.Delay(1000);
        }
    }

    void SendToService(string json) => _out?.Writer.TryWrite(json);

    static async Task WriteLoop(Stream pipe, System.Threading.Channels.Channel<string> q)
    {
        var w = new StreamWriter(pipe, new UTF8Encoding(false)) { NewLine = "\n" };
        try
        {
            await foreach (var json in q.Reader.ReadAllAsync())
            {
                await w.WriteLineAsync(json).ConfigureAwait(false);
                await w.FlushAsync().ConfigureAwait(false);
            }
        }
        catch { try { pipe.Dispose(); } catch { } } // breaks the read loop -> reconnect
    }

    void OnServiceMessage(string line)
    {
        JsonNode? m;
        try { m = JsonNode.Parse(line); } catch { return; }
        var type = (string?)m?["type"];
        if (type is "init" or "config") CacheProfiles(m!["config"]);
        if (type == "init" && m!["env"] is JsonObject env) env["startup"] = Startup.IsEnabled();
        if (type == "live")
        {
            _cpu = (float?)m!["cpu"];
            _activeId = (string?)m["activeProfileId"];
            _activeName = (string?)m["activeProfileName"];
            var t = $"FanDeck · {_activeName} · CPU {_cpu:0} °C";
            _tray.Text = t.Length > 63 ? t[..63] : t;
            if (!Visible) return; // nobody is looking; skip the page update
        }
        PostToPage(type == "init" ? m!.ToJsonString() : line);
    }

    void CacheProfiles(JsonNode? cfg)
    {
        if (cfg?["profiles"] is not JsonArray arr) return;
        _profiles = arr.Select(p => ((string?)p?["id"] ?? "", (string?)p?["name"] ?? "?")).ToList();
        _activeId = (string?)cfg["activeProfileId"] ?? _activeId;
    }

    static void StartServiceElevated()
    {
        try
        {
            // One UAC prompt, only when the user asks for it.
            Process.Start(new ProcessStartInfo("sc.exe", "start FanDeck")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (Win32Exception) { /* user cancelled UAC */ }
    }

    // --- tray ------------------------------------------------------------------

    void BuildMenu()
    {
        _menu.Items.Clear();
        _menu.Items.Add(new ToolStripMenuItem("Open FanDeck", null, (_, _) => ShowMe()) { Font = new Font(_menu.Font, FontStyle.Bold) });
        _menu.Items.Add(new ToolStripSeparator());
        if (_profiles.Count == 0)
            _menu.Items.Add(new ToolStripMenuItem("Service not connected") { Enabled = false });
        foreach (var (id, name) in _profiles)
        {
            var pid = id;
            _menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) =>
                SendToService(new JsonObject { ["cmd"] = "setProfile", ["id"] = pid }.ToJsonString()))
            { Checked = id == _activeId });
        }
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Close tray icon (fans stay managed)", null, (_, _) => { _exiting = true; Close(); });
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) PostToPage("{\"type\":\"opened\"}"); // back from the tray: start on the leftmost tab
        if (Visible && _out != null) SendToService("{\"cmd\":\"ready\"}"); // refresh after being hidden
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; Hide();
            return;
        }
        _exiting = true;
        _pipe?.Dispose();
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    static Icon MakeIcon()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("FanDeck.logo.ico")!;
        return new Icon(s);
    }

    class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Panel;
        public override Color ImageMarginGradientBegin => Theme.Panel;
        public override Color ImageMarginGradientMiddle => Theme.Panel;
        public override Color ImageMarginGradientEnd => Theme.Panel;
        public override Color MenuBorder => Theme.Line;
        public override Color MenuItemBorder => Theme.Hover;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color SeparatorDark => Theme.Line;
        public override Color SeparatorLight => Theme.Panel;
        public override Color CheckBackground => Theme.Accent;
        public override Color CheckSelectedBackground => Theme.AccentHi;
        public override Color CheckPressedBackground => Theme.Accent;
    }
}

/// <summary>Tray icon at sign-in. The app runs unelevated, so a plain Run key works with no UAC.</summary>
static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue("FanDeck") != null;
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue("FanDeck", $"\"{Environment.ProcessPath}\" --minimized");
        else k.DeleteValue("FanDeck", false);
    }
}
