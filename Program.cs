using System.Text;
using LibreHardwareMonitor.Hardware;

namespace FanDeck;

static class Program
{
    static HardwareService? _hw;

    [STAThread]
    static int Main(string[] args)
    {
        // --probe <file>: read-only hardware report, writes nothing to the fans.
        if (args.Length >= 2 && args[0] == "--probe") return Probe(args[1]);

        using var single = new Mutex(true, "Global\\FanDeck", out bool first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();
        // Whatever happens, give the fans back to the BIOS on the way out.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _hw?.RestoreAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _hw?.RestoreAll();
        Application.ThreadException += (_, e) =>
        {
            _hw?.RestoreAll();
            MessageBox.Show(e.Exception.ToString(), "FanDeck crashed — fans returned to BIOS");
            Application.Exit();
        };

        try { _hw = new HardwareService(); }
        catch (Exception ex)
        {
            MessageBox.Show("Couldn't open the hardware monitor:\n\n" + ex.Message, "FanDeck");
            return 1;
        }

        var cfg = AppConfig.Load();
        Application.Run(new MainForm(_hw, cfg, args.Contains("--minimized")));
        _hw.Dispose();
        return 0;
    }

    static int Probe(string path)
    {
        var sb = new StringBuilder();
        try
        {
            sb.AppendLine($"PawnIO installed: {HardwareService.PawnIoInstalled}");
            sb.AppendLine($"Conflicting services: {string.Join(", ", HardwareService.ConflictingServices())}");
            var pc = new Computer { IsMotherboardEnabled = true, IsCpuEnabled = true, IsGpuEnabled = true };
            pc.Open();
            void Dump(IHardware h, string ind)
            {
                h.Update();
                sb.AppendLine($"{ind}[{h.HardwareType}] {h.Name}  ({h.Identifier})");
                foreach (var s in h.Sensors.Where(s => s.SensorType is SensorType.Fan or SensorType.Control or SensorType.Temperature))
                    sb.AppendLine($"{ind}   {s.SensorType,-12} {s.Name,-24} {s.Value,8:0.0}  {s.Identifier}  {(s.Control != null ? "CONTROLLABLE" : "")}");
                foreach (var sub in h.SubHardware) Dump(sub, ind + "    ");
            }
            foreach (var h in pc.Hardware) Dump(h, "");
            pc.Close();
        }
        catch (Exception ex) { sb.AppendLine("ERROR: " + ex); }
        File.WriteAllText(path, sb.ToString());
        return 0;
    }
}
