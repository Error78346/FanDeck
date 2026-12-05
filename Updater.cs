using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Win32;

/// <summary>Update checker: looks at the newest GitHub release and installs its FanDeck-Setup-*.exe.</summary>
static class Updater
{
    const string Repo = "Error78346/FanDeck";
    const string RegKey = @"Software\FanDeck";
    static readonly HttpClient Http = MakeClient();

    static HttpClient MakeClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("FanDeck-Updater");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public static string Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public record Release(string Version, string Notes, string PageUrl, string? AssetUrl, string? AssetName);

    static Version Parse(string s)
    {
        var t = s.Trim().TrimStart('v', 'V');
        var cut = t.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) t = t[..cut];
        return Version.TryParse(t, out var v) ? v : new Version(0, 0);
    }

    /// <summary>The latest release if it is newer than this build, else null. Throws on network errors.</summary>
    public static async Task<Release?> CheckAsync()
    {
        using var res = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // no releases yet
        res.EnsureSuccessStatusCode();
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        var tag = (string?)j["tag_name"] ?? "";
        if (Parse(tag) <= Parse(Current)) return null;
        string? url = null, name = null;
        foreach (var a in j["assets"]?.AsArray() ?? new JsonArray())
        {
            var n = (string?)a?["name"] ?? "";
            if (n.StartsWith("FanDeck-Setup", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            { url = (string?)a!["browser_download_url"]; name = n; break; }
        }
        var notes = ((string?)j["body"] ?? "").Trim();
        if (notes.Length > 600) notes = notes[..600] + "…";
        return new Release(tag.TrimStart('v', 'V'), notes, (string?)j["html_url"] ?? $"https://github.com/{Repo}/releases", url, name);
    }

    public static string? SkippedVersion
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RegKey); return k?.GetValue("SkipVersion") as string; }
        set { using var k = Registry.CurrentUser.CreateSubKey(RegKey); k.SetValue("SkipVersion", value ?? ""); }
    }

    /// <summary>Downloads the installer, runs it elevated (one UAC prompt) and reopens FanDeck afterwards.</summary>
    public static async Task InstallAsync(Release rel, Action<double> progress)
    {
        if (rel.AssetUrl == null) throw new InvalidOperationException("The release has no installer attached.");
        var dir = Path.Combine(Path.GetTempPath(), "FanDeck-update");
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, rel.AssetName!);

        using (var res = await Http.GetAsync(rel.AssetUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            res.EnsureSuccessStatusCode();
            var total = res.Content.Headers.ContentLength ?? 0;
            await using var src = await res.Content.ReadAsStreamAsync();
            await using var fs = File.Create(dest);
            var buf = new byte[81920]; long got = 0; int n;
            while ((n = await src.ReadAsync(buf)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, n));
                got += n;
                if (total > 0) progress((double)got / total);
            }
            if (total > 0 && got != total) throw new IOException("The download was incomplete.");
        }

        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FanDeck", "FanDeck.exe");
        var setup = Process.Start(new ProcessStartInfo(dest, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")
            { UseShellExecute = true, Verb = "runas" }); // throws if the user declines UAC
        if (setup == null) throw new InvalidOperationException("Couldn't start the installer.");
        // An unelevated helper waits for the installer, then reopens the window (so FanDeck doesn't come back elevated).
        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -WindowStyle Hidden -Command \"Wait-Process -Id {setup.Id} -ErrorAction SilentlyContinue; Start-Process '{exe}'\"")
            { UseShellExecute = false, CreateNoWindow = true });
    }
}
