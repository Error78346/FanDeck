using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FanDeck;

/// <summary>
/// The fan controller proper: owns the hardware, runs the 1 s control loop, and serves
/// the UI over a named pipe (newline-delimited JSON). Runs inside the FanDeck service as SYSTEM.
/// </summary>
public sealed class Engine : IDisposable
{
    public const string PipeName = "FanDeck.v2";

    readonly HardwareService _hw;
    AppConfig _cfg;
    readonly object _lock = new();
    readonly List<Client> _clients = new();
    readonly CancellationTokenSource _cts = new();
    System.Threading.Timer? _timer;
    int _ticking;
    DateTime _last = DateTime.UtcNow;
    bool _dirty;
    int _saveCountdown;
    List<string> _conflicts = new();
    DateTime _conflictsAt = DateTime.MinValue;
    string? _autoCandidate;
    float _autoHeld;
    string? _autoReason;
    LightingEngine? _light;
    LcdEngine? _lcd;
    bool _openRgbRunning;

    public Engine()
    {
        _hw = new HardwareService();
        _cfg = AppConfig.Load(_hw);
        SetUpLighting();
        SetUpLcd();
    }

    /// <summary>First run of the screen editor: bring over TRCC's themes, else make a simple one.</summary>
    void SetUpLcd()
    {
        var lcd = _cfg.Lcd ??= new LcdConfig();
        if (lcd.Themes.Count > 0) return;
        try { TrccImport.Run(lcd, TrccSensor); } catch { }
        if (lcd.Themes.Count == 0) lcd.Themes.Add(DefaultTheme());
        lcd.ActiveThemeId ??= lcd.Themes[0].Id;
        MarkDirty();
    }

    LcdTheme DefaultTheme()
    {
        var theme = new LcdTheme { Name = "Stats" };
        int row = 0;
        foreach (var (label, main, sub) in new[] { ("CPU", 0, 1), ("GPU", 1, 1), ("CPU load", 0, 2), ("GPU load", 1, 2) })
        {
            if (TrccSensor(main, sub) is not string id) continue;
            double y = 140 + row++ * 190;
            theme.Elements.Add(new LcdElement { Type = "text", Text = label, X = 240, Y = y - 60, Size = 34, Color = "#22c55e" });
            theme.Elements.Add(new LcdElement { Type = "sensor", Sensor = id, X = 240, Y = y + 20, Size = 100, Bold = true });
        }
        return theme;
    }

    /// <summary>The sensor matching TRCC's (category, metric) codes.</summary>
    string? TrccSensor(int main, int sub)
    {
        static string Kind(TempSource t) => t.Sensor.Hardware.HardwareType.ToString();
        string? Of(IEnumerable<TempSource> list, string kind, string type, params string[] names)
        {
            var mine = list.Where(t => Kind(t).StartsWith(kind) && t.Sensor.SensorType.ToString() == type)
                .OrderBy(t => t.Group.Contains("Virtual")).ToList(); // RAM, not the page file
            foreach (var n in names)
                if (mine.FirstOrDefault(t => t.Sensor.Name.Contains(n, StringComparison.OrdinalIgnoreCase)) is { } hit) return hit.Id;
            return mine.FirstOrDefault()?.Id;
        }
        string? Fan(Func<FanChannel, bool> pick, int skip = 0) =>
            _hw.Fans.Where(f => f.Rpm != null && pick(f)).Skip(skip).FirstOrDefault() is { } fan ? "rpm:" + fan.Id : null;
        return (main, sub) switch
        {
            (0, 1) => _hw.CpuTemp?.Id,
            (0, 2) => Of(_hw.Loads, "Cpu", "Load", "Total"),
            (0, 3) => Of(_hw.Extras, "Cpu", "Clock", "Core #1"),
            (0, 4) => Of(_hw.Extras, "Cpu", "Power", "Package"),
            (1, 1) => Of(_hw.Temps, "Gpu", "Temperature", "Core"),
            (1, 2) => Of(_hw.Loads, "Gpu", "Load", "D3D 3D"),
            (1, 3) => Of(_hw.Extras, "Gpu", "Clock", "Core"),
            (1, 4) => Of(_hw.Extras, "Gpu", "Power", "Package", "Core"),
            (2, 1) => Of(_hw.Temps, "Memory", "Temperature"),
            (2, 2) => Of(_hw.Loads, "Memory", "Load", "Memory"),
            (2, 3) => Of(_hw.Extras, "Memory", "Clock"),
            (2, 4) => Of(_hw.Extras, "Memory", "Data", "Available"),
            (3, 1) => Of(_hw.Temps, "Storage", "Temperature"),
            (3, 2) => Of(_hw.Loads, "Storage", "Load", "Total Activity"),
            (3, 3) => Of(_hw.Extras, "Storage", "Throughput", "Read"),
            (3, 4) => Of(_hw.Extras, "Storage", "Throughput", "Write"),
            (4, 1) => Of(_hw.Extras, "Network", "Throughput", "Upload"),
            (4, 2) => Of(_hw.Extras, "Network", "Throughput", "Download"),
            (4, 3) => Of(_hw.Extras, "Network", "Data", "Uploaded"),
            (4, 4) => Of(_hw.Extras, "Network", "Data", "Downloaded"),
            (5, 1) => Fan(f => f.Control.Name.Contains("CPU")),
            (5, 2) => Fan(f => f.IsGpu),
            (5, 3) => Fan(f => !f.IsGpu && !f.Control.Name.Contains("CPU")),
            (5, 4) => Fan(f => !f.IsGpu && !f.Control.Name.Contains("CPU"), 1),
            _ => null,
        };
    }

    /// <summary>Everything the screen can show, read under the lock the control loop uses.</summary>
    List<LcdReading> LcdReadings()
    {
        lock (_lock)
        {
            var list = new List<LcdReading>();
            list.AddRange(_hw.Temps.Select(t => new LcdReading(t.Id, t.Label, "°C", t.Sensor.Value, 100)));
            list.AddRange(_hw.Loads.Select(t => new LcdReading(t.Id, t.Label, "%", t.Sensor.Value, 100)));
            list.AddRange(_hw.Fans.Where(f => f.Rpm != null).Select(f => new LcdReading("rpm:" + f.Id,
                _cfg.FanNames.TryGetValue(f.Id, out var name) ? name : f.DefaultName, "RPM", f.Rpm!.Value, 2500)));
            foreach (var x in _hw.Extras)
            {
                var v = x.Sensor.Value;
                list.Add(x.Sensor.SensorType.ToString() switch
                {
                    "Clock" => new LcdReading(x.Id, x.Label, "MHz", v, 5000),
                    "Power" => new LcdReading(x.Id, x.Label, "W", v, 150),
                    "Throughput" => new LcdReading(x.Id, x.Label, "KB/s", v / 1024, 100_000),
                    "Data" => new LcdReading(x.Id, x.Label, "MB", v * 1024, 32768),
                    _ => new LcdReading(x.Id, x.Label, "MB", v, 8192),
                });
            }
            return list;
        }
    }

    /// <summary>First run with lighting: adopt the user's OpenRGB effect profiles, or start with a rainbow.</summary>
    void SetUpLighting()
    {
        var lc = _cfg.Lighting ??= new LightingConfig();
        if (lc.Imported) return;
        lc.Imported = true;
        int n = 0;
        try { n = LightingEngine.ImportOpenRgb(lc, new List<string>()); } catch { }
        if (lc.Scenes.Count == 0)
            lc.Scenes.Add(new LightScene { Name = "Rainbow", Effects = { new LightEffect { Effect = "RainbowWave", Zones = { "jrainbow1", "jrainbow2" } } } });
        lc.ActiveSceneId ??= lc.Scenes[0].Id;
        lc.Enabled = n > 0; // the user was already running effects in OpenRGB: carry on with them
        MarkDirty();
    }

    /// <summary>Back from sleep/hibernation: the RGB controller lost power, so re-arm it.</summary>
    public void OnResume() { _light?.Reinit(); _lcd?.Reinit(); }

    public void Start()
    {
        _light = new LightingEngine(() => _cfg);
        _light.Start();
        _lcd = new LcdEngine(() => _cfg.Lcd, LcdReadings, () => ClientCount > 0,
            (preview, w, h, boxes) => Broadcast(new { type = "lcdPreview", preview, width = w, height = h, boxes }));
        _lcd.Start();
        _timer = new System.Threading.Timer(_ => Tick(), null, 0, 1000);
        _ = AcceptLoop(_cts.Token);
    }

    // --- control loop ------------------------------------------------------------

    void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return; // never overlap
        try
        {
            string? live = null;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                float dt = (float)Math.Clamp((now - _last).TotalSeconds, 0.1, 5);
                _last = now;
                AutoSwitchStep(dt);
                try { _hw.Tick(_cfg, dt); }
                catch (Exception ex) { Broadcast(new { type = "error", message = ex.Message }); }
                PanicSwitchStep();

                if (_dirty && --_saveCountdown <= 0) { TrySave(); }
                if (DateTime.UtcNow - _conflictsAt > TimeSpan.FromSeconds(30))
                {
                    _conflicts = HardwareService.ConflictingServices();
                    try { _openRgbRunning = System.Diagnostics.Process.GetProcessesByName("OpenRGB").Length > 0; } catch { }
                    _conflictsAt = DateTime.UtcNow;
                }
                if (ClientCount > 0) live = Json(Live());
            }
            if (live != null) BroadcastRaw(live);
        }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    /// <summary>At the emergency temperature, switch to the emergency profile and turn Auto off so it stays there.</summary>
    void PanicSwitchStep()
    {
        if (!_hw.Panic || _cfg.PanicProfileId is not string id || _cfg.Profiles.All(p => p.Id != id)) return;
        if (_cfg.ActiveProfileId == id && _cfg.Auto is not { Enabled: true }) return;
        _cfg.ActiveProfileId = id;
        if (_cfg.Auto != null) _cfg.Auto.Enabled = false;
        _autoCandidate = null; _autoHeld = 0;
        MarkDirty();
        Broadcast(new { type = "config", config = _cfg });
        Broadcast(new { type = "toast", message = $"CPU reached {_cfg.PanicTemp:0} °C: switched to {_cfg.Active.Name}, Auto off." });
    }

    /// <summary>Pick the profile from current loads; switch once the change has held for the delay.</summary>
    void AutoSwitchStep(float dt)
    {
        var auto = _cfg.Auto;
        if (auto is not { Enabled: true }) { _autoReason = null; _autoCandidate = null; return; }
        var rules = auto.Rules.Where(r => _cfg.Profiles.Any(p => p.Id == r.ProfileId)).ToList();
        string? want = null; int wantPrio = rules.Count;
        for (int i = 0; i < rules.Count; i++)
        {
            var v = _hw.ReadLoad(rules[i].SensorId);
            if (v is float load && load > rules[i].Above)
            {
                want = rules[i].ProfileId; wantPrio = i;
                var name = _hw.Loads.FirstOrDefault(l => l.Id == rules[i].SensorId)?.Label ?? "load";
                _autoReason = $"{name} {load:0}% > {rules[i].Above:0}%";
                break;
            }
        }
        if (want == null)
        {
            want = _cfg.Profiles.Any(p => p.Id == auto.BaseProfileId) ? auto.BaseProfileId : _cfg.Active.Id;
            _autoReason = "all loads below their thresholds";
        }
        if (want == _cfg.Active.Id) { _autoCandidate = null; _autoHeld = 0; return; }
        if (want != _autoCandidate) { _autoCandidate = want; _autoHeld = 0; }
        _autoHeld += dt;
        int curPrio = rules.FindIndex(r => r.ProfileId == _cfg.Active.Id);
        if (curPrio < 0) curPrio = rules.Count;
        float delay = wantPrio < curPrio ? auto.UpDelaySec : auto.DownDelaySec;
        if (_autoHeld < delay) return;
        _cfg.ActiveProfileId = want; _autoCandidate = null; _autoHeld = 0;
        MarkDirty();
        Broadcast(new { type = "config", config = _cfg });
    }

    void TrySave()
    {
        try { _cfg.Save(); _dirty = false; } catch { _saveCountdown = 5; }
    }

    void MarkDirty() { _dirty = true; _saveCountdown = 2; }

    // --- messages ----------------------------------------------------------------

    static string Json(object o) => JsonSerializer.Serialize(o, AppConfig.WireOpts);

    object Init() => new
    {
        type = "init",
        config = _cfg,
        hw = new
        {
            board = _hw.BoardName,
            superIo = _hw.SuperIoName,
            cpuTempId = _hw.CpuTemp?.Id,
            fans = _hw.Fans.Select(f => new { id = f.Id, defaultName = f.DefaultName, isGpu = f.IsGpu, hasRpm = f.Rpm != null }),
            temps = _hw.Temps.Select(t => new { id = t.Id, label = t.Label, name = t.Sensor.Name, group = t.Group, device = t.Sensor.Hardware.Identifier.ToString() }),
            loads = _hw.Loads.Select(t => new { id = t.Id, label = t.Label, name = t.Sensor.Name, group = t.Group, device = t.Sensor.Hardware.Identifier.ToString() }),
        },
        env = new
        {
            pawnIo = HardwareService.PawnIoInstalled,
            conflicts = _conflicts,
            version = typeof(Engine).Assembly.GetName().Version?.ToString(3),
            configPath = AppConfig.FilePath,
            service = true,
        },
        lcd = new
        {
            present = LcdPanel.Present(),
            sensors = LcdReadings().Select(r => new { id = r.Id, label = r.Label, unit = r.Unit }),
            fonts = LcdEngine.Fonts(),
            trccFound = TrccImport.Folder() != null,
        },
        lighting = new
        {
            zones = LightingEngine.ZoneDefs,
            effects = Effects.Specs,
            notAvailable = Effects.NotAvailable,
            openRgbFound = LightingEngine.FindOpenRgbFolder() != null,
        },
    };

    object Live() => new
    {
        type = "live",
        cpu = _hw.CpuTemp?.Sensor.Value,
        panic = _hw.Panic,
        activeProfileId = _cfg.Active.Id,
        activeProfileName = _cfg.Active.Name,
        fans = _hw.Fans.ToDictionary(f => f.Id, f => new
        {
            rpm = f.Rpm?.Value,
            duty = f.Control.Value,
            managed = f.Applied != null,
            seen = f.SeenSpinning,
        }),
        temps = _hw.Temps.ToDictionary(t => t.Id, t => t.Sensor.Value),
        loads = _hw.Loads.ToDictionary(t => t.Id, t => t.Sensor.Value),
        autoReason = _autoReason,
        lighting = _light == null ? null : new
        {
            connected = _light.Connected,
            status = _light.Status,
            fps = Math.Round(_light.Fps, 1),
            recoveries = _light.Recoveries,
            openRgbRunning = _openRgbRunning,
            frame = _light.LastFrame,
        },
        lcd = _lcd == null ? null : new
        {
            connected = _lcd.Connected,
            status = _lcd.Status,
            trccRunning = _lcd.TrccRunning,
            width = _lcd.Width,
            height = _lcd.Height,
            pm = _lcd.Pm,
            sub = _lcd.Sub,
        },
        autoPending = _autoCandidate == null ? null : _cfg.Profiles.FirstOrDefault(p => p.Id == _autoCandidate)?.Name,
        curves = _hw.CurveValues,
    };

    void OnMessage(Client from, string line)
    {
        JsonNode? m;
        try { m = JsonNode.Parse(line); } catch { return; }
        lock (_lock)
        {
            switch ((string?)m?["cmd"])
            {
                case "ready":
                    from.Send(Json(Init()));
                    from.Send(Json(Live()));
                    break;
                case "setConfig":
                    AppConfig? next = null;
                    try { next = m!["config"].Deserialize<AppConfig>(AppConfig.Opts); } catch { }
                    if (next != null) next.Auto ??= new();
                    if (next is { Profiles.Count: > 0 })
                    {
                        if (next.Profiles.All(p => p.Id != next.ActiveProfileId)) next.ActiveProfileId = next.Profiles[0].Id;
                        _cfg = next; MarkDirty();
                        _lcd?.Poke();
                        Broadcast(new { type = "config", config = _cfg }, except: from);
                    }
                    break;
                case "setProfile":
                    var id = (string?)m!["id"];
                    if (_cfg.Profiles.Any(p => p.Id == id))
                    {
                        _cfg.ActiveProfileId = id;
                        // Picking a profile by hand means "this one, please": stop auto switching over it.
                        if ((bool?)m!["manual"] != false) _cfg.Auto.Enabled = false;
                        MarkDirty();
                        Broadcast(new { type = "config", config = _cfg });
                    }
                    break;
                case "lcdUpload":
                {
                    bool mask = (string?)m!["kind"] == "mask";
                    var name = LcdAssets.SaveImage((string?)m!["data"] ?? "", mask, _cfg.Lcd);
                    if (name == null) { from.Send(Json(new { type = "toast", message = "That file couldn't be used. Pick a picture or GIF under 8 MB." })); break; }
                    ApplyAsset((string?)m!["theme"], name, mask);
                    break;
                }
                case "lcdFrames":
                {
                    var name = LcdAssets.AddFrame((int?)m!["index"] ?? 0, (int?)m!["total"] ?? 0, (int?)m!["delay"] ?? 83, (string?)m!["data"] ?? "", _cfg.Lcd);
                    if (name != null) ApplyAsset((string?)m!["theme"], name, false);
                    break;
                }
                case "lcdSource":
                {
                    var theme = _cfg.Lcd.Themes.FirstOrDefault(t => t.Id == (string?)m!["theme"]);
                    if (LcdAssets.Source(theme?.Image) is { } src)
                        from.Send(Json(new { type = "lcdSource", theme = theme!.Id, data = src.Data, width = src.Width, height = src.Height }));
                    break;
                }
                case "lcdImport":
                {
                    int n = 0;
                    try { n = TrccImport.Run(_cfg.Lcd, TrccSensor); } catch { }
                    if (n > 0) { MarkDirty(); _lcd?.Poke(); Broadcast(new { type = "config", config = _cfg }); }
                    from.Send(Json(new { type = "toast", message = n > 0 ? $"Imported {n} TRCC theme{(n == 1 ? "" : "s")}." : "No TRCC themes of your own found." }));
                    break;
                }
                case "importOpenRgb":
                {
                    var skipped = new List<string>();
                    int n = LightingEngine.ImportOpenRgb(_cfg.Lighting, skipped);
                    if (n > 0) { _cfg.Lighting.Enabled = true; MarkDirty(); Broadcast(new { type = "config", config = _cfg }); }
                    from.Send(Json(new
                    {
                        type = "toast",
                        message = n > 0 ? $"Imported {n} OpenRGB effect profile{(n == 1 ? "" : "s")}." + (skipped.Count > 0 ? $" Skipped (not available here): {string.Join(", ", skipped)}." : "")
                                        : "No OpenRGB effect profiles found.",
                    }));
                    break;
                }
                case "restoreBios":
                    foreach (var p in _cfg.Profiles) foreach (var a in p.Controls.Values) a.Enabled = false;
                    MarkDirty();
                    Broadcast(new { type = "config", config = _cfg });
                    break;
            }
        }
    }

    void ApplyAsset(string? themeId, string name, bool mask)
    {
        var theme = _cfg.Lcd.Themes.FirstOrDefault(t => t.Id == themeId) ?? _cfg.Lcd.Active;
        if (theme == null) return;
        if (mask) { theme.Mask = name; theme.MaskOn = true; theme.MaskX = theme.Width / 2.0; theme.MaskY = theme.Height / 2.0; }
        else { theme.Image = name; theme.CropX = theme.CropY = theme.CropW = theme.CropH = 0; }
        MarkDirty();
        _lcd?.Poke();
        Broadcast(new { type = "config", config = _cfg });
    }

    // --- pipe server -------------------------------------------------------------

    /// <summary>
    /// One connected UI. Sends never block the caller: messages go into a small queue that a
    /// background task drains. A client that stops reading fills its queue and is dropped, so it
    /// can never stall the control loop or other clients.
    /// </summary>
    sealed class Client
    {
        readonly Stream _pipe;
        readonly System.Threading.Channels.Channel<string> _out =
            System.Threading.Channels.Channel.CreateBounded<string>(new System.Threading.Channels.BoundedChannelOptions(32)
            { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite, SingleReader = true });
        public bool Dead { get; private set; }

        public Client(Stream pipe) { _pipe = pipe; _ = WriteLoop(); }

        public void Send(string json)
        {
            if (Dead) return;
            if (!_out.Writer.TryWrite(json) || _out.Reader.Count >= 32) Kill(); // stuck reader
        }

        public void Kill()
        {
            if (Dead) return;
            Dead = true;
            _out.Writer.TryComplete();
            try { _pipe.Dispose(); } catch { } // also breaks the read loop
        }

        async Task WriteLoop()
        {
            var w = new StreamWriter(_pipe, new UTF8Encoding(false)) { NewLine = "\n" };
            try
            {
                await foreach (var json in _out.Reader.ReadAllAsync())
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await w.WriteLineAsync(json.AsMemory(), cts.Token);
                    await w.FlushAsync(cts.Token);
                }
            }
            catch { Kill(); }
        }
    }

    int ClientCount { get { lock (_clients) return _clients.Count; } }

    void Broadcast(object msg, Client? except = null) => BroadcastRaw(Json(msg), except);

    void BroadcastRaw(string json, Client? except = null)
    {
        Client[] all;
        lock (_clients) all = _clients.ToArray();
        foreach (var c in all) if (c != except) c.Send(json);
    }

    static PipeSecurity Security()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        // Signed-in users may talk to the service, but not create pipe instances (no squatting).
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return ps;
    }

    async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, Security());
                await server.WaitForConnectionAsync(ct);
                _ = HandleClient(server, ct);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch { server?.Dispose(); await Task.Delay(1000, ct).ContinueWith(_ => { }); }
        }
    }

    async Task HandleClient(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var c = new Client(pipe);
        lock (_clients) _clients.Add(c);
        try
        {
            using var r = new StreamReader(pipe, Encoding.UTF8);
            while (!ct.IsCancellationRequested && !c.Dead)
            {
                var line = await r.ReadLineAsync(ct);
                if (line == null) break;
                if (line.Length > 4 * 1024 * 1024) break; // refuse absurd messages
                OnMessage(c, line);
            }
        }
        catch { }
        finally
        {
            lock (_clients) _clients.Remove(c);
            c.Kill();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Dispose();
        _light?.Dispose(); // lights keep their last frame
        _lcd?.Dispose();
        lock (_lock)
        {
            if (_dirty) TrySave();
            _hw.Dispose(); // hands every fan back to the BIOS
        }
    }
}

/// <summary>Windows service wrapper: starts at boot, runs as LocalSystem.</summary>
public class FanService : ServiceBase
{
    Engine? _engine;
    public FanService() { ServiceName = "FanDeck"; CanShutdown = true; CanStop = true; CanHandlePowerEvent = true; }
    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        if (status is PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeAutomatic) _engine?.OnResume();
        return true;
    }
    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(30000); // Super I/O detection may retry for a few seconds
        _engine = new Engine();
        _engine.Start();
    }
    protected override void OnStop() { _engine?.Dispose(); _engine = null; }
    protected override void OnShutdown() => OnStop();
}
