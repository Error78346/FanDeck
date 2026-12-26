using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace FanDeck;

public record TempSource(string Id, string Label, string Group, ISensor Sensor);

public class FanChannel
{
    public required ISensor Control { get; init; }
    public ISensor? Rpm { get; init; }
    public string Id => Control.Identifier.ToString();
    public string DefaultName => IsGpu ? $"{Control.Hardware.Name}" : Control.Name;
    public bool IsGpu => Control.Hardware.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel;
    /// <summary>Last % we wrote; null means the BIOS owns this fan.</summary>
    public float? Applied { get; set; }
    /// <summary>Has a fan ever reported RPM this session (i.e. something is plugged in).</summary>
    public bool SeenSpinning { get; set; }
}

/// <summary>Owns the LibreHardwareMonitor session and applies the active profile.</summary>
public sealed class HardwareService : IDisposable
{
    Computer _pc;
    public List<FanChannel> Fans { get; } = new();
    public List<TempSource> Temps { get; } = new();
    /// <summary>Load (%) sensors used for automatic profile switching: CPU, GPU, drives, memory.</summary>
    public List<TempSource> Loads { get; } = new();
    /// <summary>Clocks, power, memory and transfer rates: only the cooler screen shows these.</summary>
    public List<TempSource> Extras { get; } = new();
    public string BoardName { get; private set; } = "?";
    public string? SuperIoName { get; private set; }
    public bool Panic { get; private set; }
    /// <summary>Latest output of every curve in the active profile, for the UI.</summary>
    public Dictionary<string, float?> CurveValues { get; } = new();

    public HardwareService()
    {
        _pc = NewComputer();
        _pc.Open();
        // Super I/O detection can fail when another tool (MSI Center) holds the shared
        // ISA bus mutex at that instant; retry a few times before giving up on the fans.
        for (int attempt = 0; attempt < 5 && !HasSuperIo(_pc); attempt++)
        {
            _pc.Close();
            Thread.Sleep(1000);
            _pc = NewComputer();
            _pc.Open();
        }
        Refresh();
        Discover();
    }

    static Computer NewComputer() => new()
    {
        IsMotherboardEnabled = true,
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsStorageEnabled = true,
        IsMemoryEnabled = true,
        IsNetworkEnabled = true,
    };

    static bool HasSuperIo(Computer pc) =>
        All(pc.Hardware).Any(h => h.HardwareType == HardwareType.SuperIO);

    void Refresh()
    {
        foreach (var hw in _pc.Hardware)
        {
            hw.Update();
            foreach (var sub in hw.SubHardware) sub.Update();
        }
        foreach (var f in Fans) if (f.Rpm?.Value > 0) f.SeenSpinning = true;
    }

    static IEnumerable<IHardware> All(IEnumerable<IHardware> hws)
    {
        foreach (var h in hws)
        {
            yield return h;
            foreach (var s in All(h.SubHardware)) yield return s;
        }
    }

    void Discover()
    {
        foreach (var hw in All(_pc.Hardware))
        {
            if (hw.HardwareType == HardwareType.Motherboard) BoardName = hw.Name;
            if (hw.HardwareType == HardwareType.SuperIO) SuperIoName = hw.Name;
            // Motherboard headers (Super I/O) and GPU fans both expose writable Control sensors.
            var rpms = hw.Sensors.Where(s => s.SensorType == SensorType.Fan).ToList();
            foreach (var c in hw.Sensors.Where(s => s.SensorType == SensorType.Control && s.Control != null))
            {
                // Fan inputs and PWM outputs share an index within a device.
                var rpm = rpms.FirstOrDefault(r => r.Index == c.Index);
                Fans.Add(new FanChannel { Control = c, Rpm = rpm, SeenSpinning = rpm?.Value > 0 });
            }
            foreach (var t in hw.Sensors.Where(s => s.SensorType == SensorType.Temperature))
                Temps.Add(new TempSource(t.Identifier.ToString(), $"{hw.Name} › {t.Name}", hw.Name, t));
            foreach (var l in hw.Sensors.Where(s => s.SensorType == SensorType.Load && UsefulLoad(s)))
                Loads.Add(new TempSource(l.Identifier.ToString(), $"{hw.Name} › {l.Name}", hw.Name, l));
            foreach (var x in hw.Sensors.Where(s => s.SensorType is SensorType.Clock or SensorType.Power
                         or SensorType.Data or SensorType.SmallData or SensorType.Throughput))
                Extras.Add(new TempSource(x.Identifier.ToString(), $"{hw.Name} › {x.Name}", hw.Name, x));
        }
    }

    // Keep the loads that say what the PC is doing; per-core, per-engine and per-direction ones are noise.
    static bool UsefulLoad(ISensor s)
    {
        var n = s.Name;
        if (s.Hardware.HardwareType == HardwareType.Cpu) return n.StartsWith("CPU Total") || n.StartsWith("CPU Core Max");
        if (n.StartsWith("D3D ")) return n is "D3D 3D" or "D3D Video Decode" or "D3D Compute 0";
        if (n is "Read Activity" or "Write Activity") return false;
        return !n.Contains("Used Space", StringComparison.OrdinalIgnoreCase);
    }

    public float? ReadLoad(string? id)
    {
        if (id == null) return null;
        var v = Loads.FirstOrDefault(l => l.Id == id)?.Sensor.Value;
        return v is >= 0 and <= 100 ? v : null;
    }

    /// <summary>Best guess at the CPU package temperature, for defaults and panic mode.</summary>
    public TempSource? CpuTemp =>
        Temps.FirstOrDefault(t => t.Sensor.Hardware.HardwareType == HardwareType.Cpu && t.Sensor.Name.Contains("Tctl"))
        ?? Temps.FirstOrDefault(t => t.Sensor.Hardware.HardwareType == HardwareType.Cpu && t.Sensor.Name.Contains("Package"))
        ?? Temps.FirstOrDefault(t => t.Sensor.Hardware.HardwareType == HardwareType.Cpu);

    public float? ReadTemp(string? id)
    {
        if (id == null) return null;
        var v = Temps.FirstOrDefault(t => t.Id == id)?.Sensor.Value;
        // Reject garbage readings (disconnected thermistors often report 0 or 127+).
        return v is > 1 and < 125 ? v : null;
    }

    /// <summary>Curve output in %, or null if its sensor is unreadable. Mix recursion is cycle-guarded.</summary>
    float? Evaluate(Profile p, string? curveId, HashSet<string> visiting)
    {
        var c = p.Curves.FirstOrDefault(x => x.Id == curveId);
        if (c == null || !visiting.Add(c.Id)) return null;
        try
        {
            switch (c.Type)
            {
                case CurveType.Flat: return Math.Clamp(c.FlatPercent, 0, 100);
                case CurveType.Graph: return ReadTemp(c.SourceId) is float t ? c.Interpolate(t) : null;
                default:
                    var vals = c.Inputs.Select(i => Evaluate(p, i, visiting)).ToList();
                    if (vals.Count == 0 || vals.Any(v => v == null)) return null;
                    var xs = vals.Select(v => v!.Value);
                    float mixed = c.Function switch
                    {
                        MixFunction.Min => xs.Min(),
                        MixFunction.Average => xs.Average(),
                        _ => xs.Max(),
                    };
                    float scaled = mixed * Math.Clamp(c.Ratio, 0, 400) / 100f;
                    return Math.Clamp(Math.Max(scaled, c.MinPercent), 0, 100);
            }
        }
        finally { visiting.Remove(c.Id); }
    }

    /// <summary>One control step: read sensors, evaluate curves, write PWM.</summary>
    public void Tick(AppConfig cfg, float dtSeconds)
    {
        Refresh();
        var profile = cfg.Active;
        var cpu = CpuTemp?.Sensor.Value;
        Panic = cpu >= cfg.PanicTemp;
        // With an emergency profile set, the engine switches to it instead of forcing 100%.
        bool force = Panic && !cfg.Profiles.Any(p => p.Id == cfg.PanicProfileId);

        CurveValues.Clear();
        foreach (var c in profile.Curves) CurveValues[c.Id] = Evaluate(profile, c.Id, new());

        foreach (var fan in Fans)
        {
            var a = profile.For(fan.Id);
            if (!a.Enabled || a.CurveId == null || profile.Curves.All(c => c.Id != a.CurveId))
            {
                if (fan.Applied != null) { fan.Control.Control.SetDefault(); fan.Applied = null; }
                continue;
            }

            // Lost sensor → full speed; panic → full speed.
            float target = CurveValues.GetValueOrDefault(a.CurveId) ?? 100;
            if (force) target = 100;
            target = Math.Clamp(target, 0, 100);

            // Ramp limiting so fans don't surge and pulse on short temp spikes.
            float cur = fan.Applied ?? fan.Control.Value ?? target;
            float next = target > cur
                ? Math.Min(target, cur + cfg.RampUpPerSec * dtSeconds)
                : Math.Max(target, cur - cfg.RampDownPerSec * dtSeconds);
            if (force) next = 100;

            fan.Control.Control.SetSoftware(next);
            fan.Applied = next;
        }
    }

    /// <summary>Hand every fan back to the BIOS curve.</summary>
    public void RestoreAll()
    {
        foreach (var f in Fans)
        {
            try { f.Control.Control.SetDefault(); } catch { }
            f.Applied = null;
        }
    }

    public void Dispose()
    {
        RestoreAll();
        _pc.Close();
    }

    // --- environment checks -------------------------------------------------

    static bool ServiceExists(string name) =>
        Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}") != null;

    public static bool PawnIoInstalled => ServiceExists("PawnIO");

    public static List<string> ConflictingServices() =>
        new[] { "MSI_Center_Service", "MSI_Case_Service", "Mystic_Light_Service", "LEDKeeper2", "Dragon Center Service" }.Where(IsRunning).ToList();

    static bool IsRunning(string svc)
    {
        try
        {
            using var sc = new System.Diagnostics.Process();
            sc.StartInfo = new("sc.exe", $"query \"{svc}\"")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            sc.Start();
            var o = sc.StandardOutput.ReadToEnd();
            sc.WaitForExit();
            return o.Contains("RUNNING");
        }
        catch { return false; }
    }
}
