using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanDeck;

public enum FanMode { Bios, Fixed, Curve }

public class CurvePoint
{
    public float Temp { get; set; }
    public float Percent { get; set; }
    public CurvePoint() { }
    public CurvePoint(float t, float p) { Temp = t; Percent = p; }
}

public class FanSetting
{
    public string ControlId { get; set; } = "";
    public string? Nickname { get; set; }
    public FanMode Mode { get; set; } = FanMode.Bios;
    public float FixedPercent { get; set; } = 50;
    public string? SourceId { get; set; }
    public List<CurvePoint> Curve { get; set; } = DefaultCurve();

    public static List<CurvePoint> DefaultCurve() => new()
    {
        new(30, 25), new(50, 35), new(65, 55), new(75, 80), new(85, 100),
    };

    /// <summary>Linear interpolation over the curve; flat beyond the ends.</summary>
    public float Evaluate(float temp)
    {
        var pts = Curve.OrderBy(p => p.Temp).ToList();
        if (pts.Count == 0) return 100;
        if (temp <= pts[0].Temp) return pts[0].Percent;
        for (int i = 1; i < pts.Count; i++)
        {
            if (temp <= pts[i].Temp)
            {
                var a = pts[i - 1]; var b = pts[i];
                float span = b.Temp - a.Temp;
                if (span <= 0) return b.Percent;
                return a.Percent + (b.Percent - a.Percent) * (temp - a.Temp) / span;
            }
        }
        return pts[^1].Percent;
    }
}

public class AppConfig
{
    public List<FanSetting> Fans { get; set; } = new();
    /// <summary>Any CPU temperature at or above this forces every managed fan to 100%.</summary>
    public float PanicTemp { get; set; } = 90;
    /// <summary>Max % per second a fan may slow down (avoids pulsing).</summary>
    public float RampDownPerSec { get; set; } = 3;
    /// <summary>Max % per second a fan may speed up.</summary>
    public float RampUpPerSec { get; set; } = 15;

    static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FanDeck");
    public static string FilePath => Path.Combine(Dir, "config.json");

    static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public FanSetting For(string controlId)
    {
        var s = Fans.FirstOrDefault(f => f.ControlId == controlId);
        if (s == null) { s = new FanSetting { ControlId = controlId }; Fans.Add(s); }
        return s;
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Opts) ?? new();
        }
        catch { /* corrupt config: start fresh rather than crash */ }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
        File.Move(tmp, FilePath, true);
    }
}
