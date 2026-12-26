using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FanDeck;

public enum CurveType { Graph, Flat, Mix }
public enum MixFunction { Max, Average, Min }

public class CurvePoint
{
    public float Temp { get; set; }
    public float Percent { get; set; }
    public CurvePoint() { }
    public CurvePoint(float t, float p) { Temp = t; Percent = p; }
}

/// <summary>A named, reusable speed source that controls can point at.</summary>
public class Curve
{
    public string Id { get; set; } = NewId();
    public string Name { get; set; } = "Curve";
    public CurveType Type { get; set; } = CurveType.Graph;
    // Graph
    public string? SourceId { get; set; }
    public List<CurvePoint> Points { get; set; } = new();
    // Flat
    public float FlatPercent { get; set; } = 50;
    // Mix
    public MixFunction Function { get; set; } = MixFunction.Max;
    public List<string> Inputs { get; set; } = new();
    /// <summary>Mix output is scaled by this (%), e.g. 60 = run at 60% of the inputs. Lets one group of fans follow another at a ratio.</summary>
    public float Ratio { get; set; } = 100;
    /// <summary>Mix output never drops below this (%), so a scaled-down fan doesn't stall.</summary>
    public float MinPercent { get; set; } = 0;

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>Linear interpolation over the points; flat beyond the ends.</summary>
    public float Interpolate(float temp)
    {
        var pts = Points.OrderBy(p => p.Temp).ToList();
        if (pts.Count == 0) return 100;
        if (temp <= pts[0].Temp) return pts[0].Percent;
        for (int i = 1; i < pts.Count; i++)
        {
            if (temp > pts[i].Temp) continue;
            var a = pts[i - 1]; var b = pts[i];
            float span = b.Temp - a.Temp;
            return span <= 0 ? b.Percent : a.Percent + (b.Percent - a.Percent) * (temp - a.Temp) / span;
        }
        return pts[^1].Percent;
    }
}

public enum FanRole { None, Intake, Exhaust, Cpu, Pump, Other }

/// <summary>User's description of a header: what it's for and how many fans hang off it.</summary>
public class FanMeta
{
    public FanRole Role { get; set; } = FanRole.None;
    public int Count { get; set; } = 1;
    public string? Note { get; set; }
}

/// <summary>Which curve drives a fan header in a profile. Disabled = BIOS owns it.</summary>
public class Assignment
{
    public bool Enabled { get; set; }
    public string? CurveId { get; set; }
}

public class Profile
{
    public string Id { get; set; } = Curve.NewId();
    public string Name { get; set; } = "Profile";
    public List<Curve> Curves { get; set; } = new();
    public Dictionary<string, Assignment> Controls { get; set; } = new();

    public Assignment For(string controlId)
    {
        if (!Controls.TryGetValue(controlId, out var a)) Controls[controlId] = a = new Assignment();
        return a;
    }

    public Profile Clone(string name)
    {
        var json = JsonSerializer.Serialize(this, AppConfig.Opts);
        var p = JsonSerializer.Deserialize<Profile>(json, AppConfig.Opts)!;
        p.Id = Curve.NewId(); p.Name = name;
        return p;
    }
}

/// <summary>"Use this profile while that load is above N%".</summary>
public class AutoRule
{
    public string? ProfileId { get; set; }
    public string? SensorId { get; set; }
    public float Above { get; set; } = 50;
}

/// <summary>Picks the profile from what the PC is doing. Rules are checked top to bottom; the first that holds wins.</summary>
public class AutoSwitch
{
    public bool Enabled { get; set; }
    /// <summary>Profile to use when no rule holds (e.g. Silent).</summary>
    public string? BaseProfileId { get; set; }
    public List<AutoRule> Rules { get; set; } = new();
    /// <summary>A heavier profile kicks in after the load has held this long.</summary>
    public float UpDelaySec { get; set; } = 3;
    /// <summary>Going back to a quieter profile waits this long, so fans don't yo-yo between loading screens.</summary>
    public float DownDelaySec { get; set; } = 20;
}

/// <summary>One RGB header/zone: the user's name for it and how many LEDs are on it.</summary>
/// <summary>One thing placed on the cooler screen. X/Y are its centre in screen pixels.</summary>
public class LcdElement
{
    public string Id { get; set; } = Curve.NewId();
    /// <summary>"text", "sensor", "time", "date", "weekday", "gauge" or "bar".</summary>
    public string Type { get; set; } = "text";
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>Text height in pixels; a gauge's diameter; a bar's width.</summary>
    public double Size { get; set; } = 48;
    /// <summary>Null = the default font.</summary>
    public string? Font { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public string Color { get; set; } = "#ffffff";
    public string? Text { get; set; }
    public string? Sensor { get; set; }
    /// <summary>Date/time format string.</summary>
    public string? Format { get; set; }
    public bool ShowUnit { get; set; } = true;
}

public class LcdTheme
{
    public string Id { get; set; } = Curve.NewId();
    public string Name { get; set; } = "Theme";
    public int Width { get; set; } = 480;
    public int Height { get; set; } = 854;
    public string Background { get; set; } = "#0d0f10";
    /// <summary>File (or folder of video frames) in the lcd folder.</summary>
    public string? Image { get; set; }
    /// <summary>Part of the picture shown, as fractions of it. CropW 0 = fill the screen, centred.</summary>
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double CropW { get; set; }
    public double CropH { get; set; }
    public double Dim { get; set; }
    /// <summary>A transparent picture drawn over the background, centred on MaskX/MaskY.</summary>
    public string? Mask { get; set; }
    public bool MaskOn { get; set; }
    public double MaskX { get; set; }
    public double MaskY { get; set; }
    public bool Shadow { get; set; } = true;
    public List<LcdElement> Elements { get; set; } = new();
}

/// <summary>What the CPU cooler's little screen shows.</summary>
public class LcdConfig
{
    public bool Enabled { get; set; } = true;
    public double Brightness { get; set; } = 100;
    public int Rotate { get; set; } = 90;
    public string DefaultFont { get; set; } = "Segoe UI";
    public string? ActiveThemeId { get; set; }
    public List<LcdTheme> Themes { get; set; } = new();

    [JsonIgnore]
    public LcdTheme? Active => Themes.FirstOrDefault(t => t.Id == ActiveThemeId) ?? Themes.FirstOrDefault();
}

public class VisualProfile
{
    public string Id { get; set; } = Curve.NewId();
    public string Name { get; set; } = "Look";
    public string? SceneId { get; set; }
    public string? ThemeId { get; set; }
}

public class LightZone
{
    public string? Name { get; set; }
    public int LedCount { get; set; }
    public bool Reverse { get; set; }
}

/// <summary>One effect running on some zones (like a row in the OpenRGB Effects plugin).</summary>
public class LightEffect
{
    public string Id { get; set; } = Curve.NewId();
    public string Effect { get; set; } = "RainbowWave";
    public bool Enabled { get; set; } = true;
    public List<string> Zones { get; set; } = new();
    public double Speed { get; set; } = 50;
    public double Brightness { get; set; } = 100;
    public List<string> Colors { get; set; } = new();
    public bool RandomColors { get; set; }
    /// <summary>"Paint" effect: a hex colour per LED, keyed by zone id. LEDs past the end (or null) are off.</summary>
    public Dictionary<string, List<string?>> Paint { get; set; } = new();
    public Dictionary<string, double> Options { get; set; } = new();
}

/// <summary>A named set of effects, like an Effects-plugin profile.</summary>
public class LightScene
{
    public string Id { get; set; } = Curve.NewId();
    public string Name { get; set; } = "Scene";
    public List<LightEffect> Effects { get; set; } = new();
}

public class LightingConfig
{
    public bool Enabled { get; set; }
    public double Brightness { get; set; } = 100;
    public Dictionary<string, LightZone> Zones { get; set; } = new();
    public List<LightScene> Scenes { get; set; } = new();
    public string? ActiveSceneId { get; set; }
    /// <summary>Set once we've tried adopting the user's OpenRGB effect profiles.</summary>
    public bool Imported { get; set; }

    [JsonIgnore]
    public LightScene? Active => Scenes.FirstOrDefault(s => s.Id == ActiveSceneId) ?? Scenes.FirstOrDefault();
}

public class AppConfig
{
    public int Version { get; set; } = 2;
    public List<Profile> Profiles { get; set; } = new();
    public string? ActiveProfileId { get; set; }
    /// <summary>Fan names are global: the header doesn't change between profiles.</summary>
    public Dictionary<string, string> FanNames { get; set; } = new();
    public bool HideUnconnected { get; set; } = true;
    /// <summary>What's plugged into each header (role, how many fans via splitters, a note). Global like names.</summary>
    public Dictionary<string, FanMeta> FanMeta { get; set; } = new();
    /// <summary>Headers the user hid, e.g. chip channels the board doesn't actually wire up.</summary>
    public List<string> HiddenFans { get; set; } = new();
    /// <summary>User's names for sensor devices (keyed by hardware id, e.g. /nvme/0), e.g. "Games SSD".</summary>
    public Dictionary<string, string> DeviceNames { get; set; } = new();
    public AutoSwitch Auto { get; set; } = new();
    /// <summary>Order the user dragged the UI's cards into, per group ("fans", "ports", …).</summary>
    public Dictionary<string, List<string>> CardOrder { get; set; } = new();
    /// <summary>Visual profiles: a lighting scene and a screen theme picked together. No active one = pick each on its own.</summary>
    public List<VisualProfile> Visuals { get; set; } = new();
    public string? ActiveVisualId { get; set; }
    public LightingConfig Lighting { get; set; } = new();
    public LcdConfig Lcd { get; set; } = new();
    /// <summary>Any CPU temperature at or above this forces every managed fan to 100%.</summary>
    public float PanicTemp { get; set; } = 90;
    /// <summary>Profile to switch to (and turn Auto off) at PanicTemp, instead of forcing every fan to 100%. Null = 100%.</summary>
    public string? PanicProfileId { get; set; }
    public float RampDownPerSec { get; set; } = 3;
    public float RampUpPerSec { get; set; } = 15;

    [JsonIgnore]
    public Profile Active => Profiles.FirstOrDefault(p => p.Id == ActiveProfileId) ?? Profiles[0];

    // Owned by the service (SYSTEM), so it lives machine-wide rather than in a user profile.
    static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanDeck");
    public static string FolderPath => Dir;
    public static string FilePath => Path.Combine(Dir, "config.json");

    public static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Same shape, one line: the pipe protocol is newline-delimited.</summary>
    public static readonly JsonSerializerOptions WireOpts = new(Opts) { WriteIndented = false };

    public static AppConfig Load(HardwareService hw)
    {
        AppConfig? cfg = null;
        try
        {
            var path = File.Exists(FilePath) ? FilePath : LegacyUserConfig();
            if (path != null)
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                cfg = node?["version"] is null && node?["Version"] is null
                    ? MigrateV1(node, hw)
                    : node.Deserialize<AppConfig>(Opts);
            }
        }
        catch { /* corrupt config: start fresh rather than crash */ }
        cfg ??= new AppConfig();
        if (cfg.Profiles.Count == 0) cfg.Profiles.AddRange(Presets(hw));
        if (cfg.Profiles.All(p => p.Id != cfg.ActiveProfileId)) cfg.ActiveProfileId = cfg.Profiles[0].Id;
        return cfg;
    }

    /// <summary>Before the service existed, settings lived in a user's %APPDATA%; adopt the newest.</summary>
    static string? LegacyUserConfig()
    {
        try
        {
            var users = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "Users");
            return Directory.GetDirectories(users)
                .Select(u => Path.Combine(u, "AppData", "Roaming", "FanDeck", "config.json"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
        File.Move(tmp, FilePath, true);
    }

    // --- presets ---------------------------------------------------------------

    static Curve Graph(string name, string? src, params (float t, float p)[] pts) => new()
    {
        Name = name, Type = CurveType.Graph, SourceId = src,
        Points = pts.Select(x => new CurvePoint(x.t, x.p)).ToList(),
    };

    /// <summary>Silent / Balanced / Performance, wired to the headers that have a fan spinning.</summary>
    public static List<Profile> Presets(HardwareService hw)
    {
        var cpu = hw.CpuTemp?.Id;
        Profile Make(string name, Curve cpuCurve, Curve caseCurve)
        {
            var p = new Profile { Name = name, Curves = { cpuCurve, caseCurve } };
            foreach (var f in hw.Fans.Where(f => !f.IsGpu))
            {
                bool isCpu = f.DefaultName.Contains("CPU", StringComparison.OrdinalIgnoreCase);
                p.Controls[f.Id] = new Assignment
                {
                    CurveId = isCpu ? cpuCurve.Id : caseCurve.Id,
                    Enabled = f.Rpm?.Value > 0, // only take over headers with a fan on them
                };
            }
            return p;
        }
        return new()
        {
            Make("Silent",
                Graph("CPU", cpu, (40, 25), (60, 35), (72, 55), (82, 80), (88, 100)),
                Graph("Case", cpu, (40, 30), (65, 35), (78, 60), (88, 100))),
            Make("Balanced",
                Graph("CPU", cpu, (35, 30), (55, 45), (68, 65), (78, 85), (85, 100)),
                Graph("Case", cpu, (35, 35), (60, 45), (75, 70), (85, 100))),
            Make("Performance",
                Graph("CPU", cpu, (30, 45), (50, 60), (65, 85), (75, 100)),
                Graph("Case", cpu, (30, 50), (55, 65), (70, 90), (78, 100))),
        };
    }

    /// <summary>v0.1 kept one mode per fan; turn that into a "My setup" profile.</summary>
    static AppConfig MigrateV1(JsonNode? node, HardwareService hw)
    {
        var cfg = new AppConfig();
        var mine = new Profile { Name = "My setup" };
        foreach (var f in node?["Fans"]?.AsArray() ?? new JsonArray())
        {
            var id = (string?)f?["ControlId"]; if (id == null) continue;
            var nick = (string?)f?["Nickname"];
            if (!string.IsNullOrWhiteSpace(nick)) cfg.FanNames[id] = nick!;
            var label = nick ?? hw.Fans.FirstOrDefault(x => x.Id == id)?.DefaultName ?? id;
            var mode = (string?)f?["Mode"];
            if (mode == "Fixed")
            {
                var c = new Curve { Name = $"{label} fixed", Type = CurveType.Flat, FlatPercent = (float?)f?["FixedPercent"] ?? 50 };
                mine.Curves.Add(c);
                mine.Controls[id] = new Assignment { Enabled = true, CurveId = c.Id };
            }
            else if (mode == "Curve")
            {
                var c = new Curve
                {
                    Name = $"{label} curve", SourceId = (string?)f?["SourceId"],
                    Points = f?["Curve"]?.AsArray().Select(p => new CurvePoint((float?)p?["Temp"] ?? 0, (float?)p?["Percent"] ?? 100)).ToList() ?? new(),
                };
                mine.Curves.Add(c);
                mine.Controls[id] = new Assignment { Enabled = true, CurveId = c.Id };
            }
        }
        cfg.Profiles.AddRange(Presets(hw));
        if (mine.Controls.Count > 0) { cfg.Profiles.Insert(0, mine); cfg.ActiveProfileId = mine.Id; }
        cfg.PanicTemp = (float?)node?["PanicTemp"] ?? 90;
        return cfg;
    }
}
