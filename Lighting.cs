using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanDeck;

/// <summary>An RGB header on the board, as the UI and the effect engine see it.</summary>
public record LightZoneDef(string Id, string DefaultName, string Kind, int MaxLeds, int DefaultLeds, bool Resizable);

/// <summary>
/// Runs the lighting: renders the active scene's effects ~30 times a second and streams them to the
/// Mystic Light controller. Recovers by itself when the controller drops out of direct mode or
/// disappears (resume from sleep/hibernation, USB reset), which is where OpenRGB gives up.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    public static readonly LightZoneDef[] ZoneDefs =
    {
        new("jrainbow1", "JRAINBOW1", "Addressable 5V", MysticLight185.Jrainbow1Max, 40, true),
        new("jrainbow2", "JRAINBOW2", "Addressable 5V", MysticLight185.Jrainbow2Max, 40, true),
        new("jrgb1", "JRGB1", "12V RGB", 1, 1, false),
        new("jrgb2", "JRGB2", "12V RGB", 1, 1, false),
        new("onboard", "Onboard", "Board LEDs", 6, 6, false),
    };

    readonly Func<AppConfig> _cfg;
    readonly MysticLight185 _dev = new();
    readonly Thread _thread;
    readonly Dictionary<string, Dictionary<string, object>> _state = new();
    readonly Random _rng = new();
    volatile bool _stop, _reinit;
    readonly object _frameLock = new();
    Dictionary<string, string[]> _lastFrame = new();

    public string Status { get; private set; } = "starting";
    public bool Connected { get; private set; }
    public double Fps { get; private set; }
    public int Recoveries { get; private set; }

    public LightingEngine(Func<AppConfig> cfg)
    {
        _cfg = cfg;
        _thread = new Thread(Run) { IsBackground = true, Name = "FanDeck lighting", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    /// <summary>Called on resume from sleep/hibernation: reopen the device and re-arm direct mode.</summary>
    public void Reinit() => _reinit = true;

    public Dictionary<string, string[]> LastFrame { get { lock (_frameLock) return _lastFrame; } }

    public static int LedCount(LightingConfig lc, LightZoneDef z) =>
        z.Resizable && lc.Zones.TryGetValue(z.Id, out var zc) && zc.LedCount > 0 ? Math.Min(zc.LedCount, z.MaxLeds) : z.DefaultLeds;

    void Run()
    {
        bool? armedSync = null;
        var lastOpenTry = DateTime.MinValue;
        var lastCheck = DateTime.UtcNow;
        var last = DateTime.UtcNow;
        var phases = new Dictionary<string, double>();
        int frames = 0; var fpsAt = DateTime.UtcNow;

        while (!_stop)
        {
            var frameStart = DateTime.UtcNow;
            try
            {
                var lc = _cfg().Lighting;
                if (_reinit)
                {
                    _reinit = false;
                    _dev.Close(); armedSync = null; Connected = false;
                    Thread.Sleep(1500); // USB comes back a moment after resume
                    lastOpenTry = DateTime.MinValue;
                }
                if (!lc.Enabled)
                {
                    Status = "off"; Connected = _dev.IsOpen;
                    Thread.Sleep(300); last = DateTime.UtcNow; continue;
                }
                if (!_dev.IsOpen)
                {
                    if (DateTime.UtcNow - lastOpenTry < TimeSpan.FromSeconds(3)) { Thread.Sleep(200); continue; }
                    lastOpenTry = DateTime.UtcNow;
                    if (!_dev.Open()) { Connected = false; Status = "Mystic Light controller not found"; continue; }
                    armedSync = null;
                }

                // Render
                var now = DateTime.UtcNow;
                double dt = Math.Clamp((now - last).TotalSeconds, 0, 0.25); last = now;
                var zones = ZoneDefs.ToDictionary(z => z.Id, z => new Rgb[LedCount(lc, z)]);
                var scene = lc.Active;
                if (scene != null)
                {
                    foreach (var e in scene.Effects.Where(e => e.Enabled))
                    {
                        double speed = Math.Clamp(e.Speed, 1, 100) / 50.0;
                        phases.TryGetValue(e.Id, out var ph); ph += dt * speed; phases[e.Id] = ph;
                        double bright = Math.Clamp(e.Brightness, 0, 100) / 100.0;
                        foreach (var zid in e.Zones)
                        {
                            if (!zones.TryGetValue(zid, out var buf) || buf.Length == 0) continue;
                            var key = e.Id + "/" + zid + "/" + e.Effect + "/" + buf.Length;
                            if (!_state.TryGetValue(key, out var st)) _state[key] = st = new();
                            var tmp = new Rgb[buf.Length];
                            Effects.Render(new EffectCtx
                            {
                                Leds = tmp, E = e, State = st, Rng = _rng, T = ph, Dt = dt * speed,
                                Paint = e.Paint?.GetValueOrDefault(zid),
                                Reversed = lc.Zones.TryGetValue(zid, out var port) && port.Reverse,
                            });
                            for (int i = 0; i < buf.Length; i++) buf[i] = tmp[i] * bright;
                        }
                    }
                }
                double master = Math.Clamp(lc.Brightness, 0, 100) / 100.0;
                foreach (var z in ZoneDefs)
                {
                    var buf = zones[z.Id];
                    if (lc.Zones.TryGetValue(z.Id, out var zc) && zc.Reverse) Array.Reverse(buf);
                    for (int i = 0; i < buf.Length; i++) buf[i] = buf[i] * master;
                }

                // Send: arm direct mode first, and again whenever the strip lengths change the packet layout.
                bool sync = MysticLight185.UseSync(zones["jrainbow1"].Length, zones["jrainbow2"].Length);
                if (armedSync != sync)
                {
                    if (!_dev.EnableDirect(sync)) throw new IOException("enable failed");
                    armedSync = sync; Thread.Sleep(20);
                }
                if (!_dev.SendFrame(zones["onboard"], Get(zones["jrgb1"]), Get(zones["jrgb2"]), zones["jrainbow1"], zones["jrainbow2"], sync))
                    throw new IOException("write failed");
                Connected = true;
                Status = "running";

                // Every few seconds make sure the board is still listening (it resets after power loss).
                if (DateTime.UtcNow - lastCheck > TimeSpan.FromSeconds(4))
                {
                    lastCheck = DateTime.UtcNow;
                    var conf = _dev.ReadConfig();
                    if (conf != null && !MysticLight185.InDirectMode(conf)) { armedSync = null; Recoveries++; }
                }

                lock (_frameLock) _lastFrame = zones.ToDictionary(kv => kv.Key, kv => kv.Value.Select(c => c.Hex).ToArray());
                frames++;
                if ((DateTime.UtcNow - fpsAt).TotalSeconds >= 2) { Fps = frames / (DateTime.UtcNow - fpsAt).TotalSeconds; frames = 0; fpsAt = DateTime.UtcNow; }
            }
            catch (Exception ex)
            {
                // Device went away (unplug, resume, USB reset): drop it and reopen shortly.
                Status = "reconnecting: " + ex.Message; Connected = false;
                _dev.Close(); armedSync = null; Recoveries++;
                Thread.Sleep(500);
            }
            var spent = (DateTime.UtcNow - frameStart).TotalMilliseconds;
            if (spent < 33) Thread.Sleep((int)(33 - spent));
        }
    }

    static Rgb Get(Rgb[] a) => a.Length > 0 ? a[0] : Rgb.Black;

    public void Dispose()
    {
        _stop = true;
        try { _thread.Join(1500); } catch { }
        _dev.Dispose();
    }

    // --- OpenRGB import ----------------------------------------------------------------

    static readonly string[] OpenRgbZoneOrder = { "jrgb1", "jrgb2", "jrainbow1", "jrainbow2", "onboard" };

    /// <summary>The newest %APPDATA%\OpenRGB folder of any user on this PC (the service runs as SYSTEM).</summary>
    public static string? FindOpenRgbFolder()
    {
        try
        {
            var users = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "Users");
            return Directory.GetDirectories(users)
                .Select(u => Path.Combine(u, "AppData", "Roaming", "OpenRGB"))
                .Where(d => Directory.Exists(Path.Combine(d, "plugins", "settings", "effect-profiles")) || File.Exists(Path.Combine(d, "sizes.ors")))
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// Adopt the user's OpenRGB setup: LED counts from sizes.ors and every Effects-plugin profile as a
    /// scene (the plugin's startup profile becomes the active one). Returns how many scenes were added.
    /// </summary>
    public static int ImportOpenRgb(LightingConfig lc, List<string> skipped)
    {
        var dir = FindOpenRgbFolder();
        if (dir == null) return 0;

        // LED counts: sizes.ors lists LED names like "JRAINBOW1 LED 52".
        try
        {
            var sizes = Path.Combine(dir, "sizes.ors");
            if (File.Exists(sizes))
            {
                var text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(sizes));
                foreach (var (id, hdr) in new[] { ("jrainbow1", "JRAINBOW1"), ("jrainbow2", "JRAINBOW2") })
                {
                    int count = Regex.Matches(text, hdr + @" LED \d+").Select(m => m.Value).Distinct().Count();
                    if (count > 0) Zone(lc, id).LedCount = count;
                }
            }
        }
        catch { }

        string? startup = null;
        try
        {
            var es = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugins", "settings", "EffectSettings.json")));
            startup = (string?)es?["startup_profile"];
        }
        catch { }

        int added = 0;
        var profDir = Path.Combine(dir, "plugins", "settings", "effect-profiles");
        if (!Directory.Exists(profDir)) return 0;
        foreach (var file in Directory.GetFiles(profDir).OrderBy(f => f))
        {
            JsonNode? root;
            try { root = JsonNode.Parse(File.ReadAllText(file)); } catch { continue; }
            var name = Path.GetFileName(file);
            var scene = new LightScene { Name = name };
            foreach (var e in root?["Effects"]?.AsArray() ?? new JsonArray())
            {
                var cls = (string?)e?["EffectClassName"] ?? "";
                if (!Effects.Known(cls)) { if (!skipped.Contains(cls)) skipped.Add(cls); continue; }
                var fx = new LightEffect
                {
                    Effect = cls,
                    Enabled = (bool?)e?["AutoStart"] ?? true,
                    Speed = Math.Clamp((double?)e?["Speed"] ?? 50, 1, 100),
                    Brightness = Math.Clamp((double?)e?["Brightness"] ?? 100, 0, 100),
                    RandomColors = (bool?)e?["RandomColors"] ?? false,
                };
                foreach (var z in e?["ControllerZones"]?.AsArray() ?? new JsonArray())
                {
                    int idx = (int?)z?["zone_idx"] ?? -1;
                    if (((string?)z?["vendor"])?.Contains("MSI") != false && idx >= 0 && idx < OpenRgbZoneOrder.Length)
                        fx.Zones.Add(OpenRgbZoneOrder[idx]);
                }
                // An effect with no zones applied to everything in the plugin.
                if (fx.Zones.Count == 0 && ((bool?)e?["SelectAll"] ?? false)) fx.Zones.AddRange(OpenRgbZoneOrder);
                var colors = e?["CustomSettings"]?["colors"]?.AsArray() ?? e?["UserColors"]?.AsArray();
                foreach (var c in colors ?? new JsonArray())
                {
                    long v = (long?)c ?? 0; // OpenRGB stores 0x00BBGGRR
                    fx.Colors.Add($"#{v & 255:x2}{(v >> 8) & 255:x2}{(v >> 16) & 255:x2}");
                }
                var cs = e?["CustomSettings"];
                if (cs?["spread"] is JsonNode sp) fx.Options["spread"] = Math.Clamp(((double?)sp ?? 100) / 100.0, 0.25, 4);
                if (cs?["direction"] is JsonNode dn) fx.Options["reverse"] = ((int?)dn ?? 0) == 1 ? 1 : 0;
                scene.Effects.Add(fx);
            }
            if (scene.Effects.Count == 0) continue;
            var existing = lc.Scenes.FindIndex(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) { scene.Id = lc.Scenes[existing].Id; lc.Scenes[existing] = scene; }
            else lc.Scenes.Add(scene);
            if (startup != null && name.Equals(startup, StringComparison.OrdinalIgnoreCase)) lc.ActiveSceneId = scene.Id;
            added++;
        }
        return added;
    }

    static LightZone Zone(LightingConfig lc, string id) =>
        lc.Zones.TryGetValue(id, out var z) ? z : lc.Zones[id] = new LightZone();
}
