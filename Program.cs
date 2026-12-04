using System.ServiceProcess;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace FanDeck;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // --service: the boot-time Windows service (SYSTEM). Installed by the setup.
        if (args.Contains("--service")) { ServiceBase.Run(new FanService()); return 0; }

        // --engine: run the service logic in the foreground (debugging; needs an elevated prompt).
        if (args.Contains("--engine")) return RunEngine();

        // --probe <file>: read-only hardware report (needs an elevated prompt).
        if (args.Length >= 2 && args[0] == "--probe") return Probe(args[1]);

        // Otherwise: the window/tray UI, as the signed-in user. One per session;
        // a second launch asks the running copy to show its window.
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\FanDeck.Show");
        using var single = new Mutex(true, "Local\\FanDeck.UI", out bool first);
        if (!first) { showSignal.Set(); return 0; }

        ApplicationConfiguration.Initialize();
        var form = new MainForm(args.Contains("--minimized"));
        new Thread(() =>
        {
            while (showSignal.WaitOne())
                try { form.BeginInvoke(form.ShowMe); } catch { return; }
        }) { IsBackground = true }.Start();
        Application.Run(form);
        return 0;
    }

    static int RunEngine()
    {
        using var engine = new Engine();
        engine.Start();
        Console.WriteLine("FanDeck engine running. Press Enter to stop (fans go back to BIOS).");
        Console.ReadLine();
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
