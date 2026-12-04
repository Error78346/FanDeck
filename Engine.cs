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

    public Engine()
    {
        _hw = new HardwareService();
        _cfg = AppConfig.Load(_hw);
    }

    public void Start()
    {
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
                try { _hw.Tick(_cfg, dt); }
                catch (Exception ex) { Broadcast(new { type = "error", message = ex.Message }); }

                if (_dirty && --_saveCountdown <= 0) { TrySave(); }
                if (DateTime.UtcNow - _conflictsAt > TimeSpan.FromSeconds(30))
                {
                    _conflicts = HardwareService.ConflictingServices();
                    _conflictsAt = DateTime.UtcNow;
                }
                if (ClientCount > 0) live = Json(Live());
            }
            if (live != null) BroadcastRaw(live);
        }
        finally { Volatile.Write(ref _ticking, 0); }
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
            temps = _hw.Temps.Select(t => new { id = t.Id, label = t.Label, name = t.Sensor.Name, group = t.Group }),
        },
        env = new
        {
            pawnIo = HardwareService.PawnIoInstalled,
            conflicts = _conflicts,
            version = typeof(Engine).Assembly.GetName().Version?.ToString(3),
            configPath = AppConfig.FilePath,
            service = true,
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
                    if (next is { Profiles.Count: > 0 })
                    {
                        if (next.Profiles.All(p => p.Id != next.ActiveProfileId)) next.ActiveProfileId = next.Profiles[0].Id;
                        _cfg = next; MarkDirty();
                        Broadcast(new { type = "config", config = _cfg }, except: from);
                    }
                    break;
                case "setProfile":
                    var id = (string?)m!["id"];
                    if (_cfg.Profiles.Any(p => p.Id == id))
                    {
                        _cfg.ActiveProfileId = id; MarkDirty();
                        Broadcast(new { type = "config", config = _cfg });
                    }
                    break;
                case "restoreBios":
                    foreach (var p in _cfg.Profiles) foreach (var a in p.Controls.Values) a.Enabled = false;
                    MarkDirty();
                    Broadcast(new { type = "config", config = _cfg });
                    break;
            }
        }
    }

    // --- pipe server -------------------------------------------------------------

    sealed class Client
    {
        readonly StreamWriter _w;
        public Client(Stream s) => _w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        public bool Dead { get; private set; }
        public void Send(string json)
        {
            if (Dead) return;
            try { lock (_w) _w.WriteLine(json); } catch { Dead = true; }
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
            pipe.Dispose();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Dispose();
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
    public FanService() { ServiceName = "FanDeck"; CanShutdown = true; CanStop = true; }
    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(30000); // Super I/O detection may retry for a few seconds
        _engine = new Engine();
        _engine.Start();
    }
    protected override void OnStop() { _engine?.Dispose(); _engine = null; }
    protected override void OnShutdown() => OnStop();
}
